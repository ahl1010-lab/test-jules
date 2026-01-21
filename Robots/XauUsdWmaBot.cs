using System;
using System.Linq;
using System.Collections.Generic;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;
using cAlgo.Indicators;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class XauUsdWmaBot : Robot
    {
        #region Parameters

        [Parameter("Bot Label", DefaultValue = "XAU_WMA_BOT", Group = "Basic")]
        public string BotLabel { get; set; }

        [Parameter("Volume (Lots)", DefaultValue = 0.1, Group = "Basic")]
        public double BaseVolumeLots { get; set; }

        [Parameter("Max Layers", DefaultValue = 8, Group = "Trend Strategy")]
        public int MaxLayers { get; set; }

        [Parameter("Layer Step (Pips)", DefaultValue = 20, Group = "Trend Strategy")]
        public double LayerStepPips { get; set; }

        [Parameter("WMA Period", DefaultValue = 14, Group = "Trend Strategy")]
        public int WmaPeriod { get; set; }

        [Parameter("Hedge Start (Pips Loss)", DefaultValue = 30, Group = "Hedge Strategy")]
        public double HedgeStartPips { get; set; }

        [Parameter("Hedge Volume Mult", DefaultValue = 1.0, Group = "Hedge Strategy")]
        public double HedgeVolumeMultiplier { get; set; }

        [Parameter("Hedge 2 Distance (Pips)", DefaultValue = 30, Group = "Hedge Strategy")]
        public double Hedge2DistancePips { get; set; }

        [Parameter("Global Take Profit ($)", DefaultValue = 50, Group = "Risk Management")]
        public double GlobalTakeProfitAmt { get; set; }

        [Parameter("Global Stop Loss ($)", DefaultValue = 500, Group = "Risk Management")]
        public double GlobalStopLossAmt { get; set; }

        [Parameter("Cooldown (Minutes)", DefaultValue = 5, Group = "Management")]
        public int CooldownMinutes { get; set; }

        #endregion

        #region Fields

        private WeightedMovingAverage _wma;
        private DateTime _cooldownEndTime;
        private bool _isCooldownActive;
        private TradeType _currentTrendType;

        #endregion

        protected override void OnStart()
        {
            _wma = Indicators.WeightedMovingAverage(Bars.ClosePrices, WmaPeriod);
            _cooldownEndTime = DateTime.MinValue;
            _isCooldownActive = false;

            // State Recovery: If bot restarts, recover trend direction from existing Layer 1
            var positions = Positions.FindAll(BotLabel, SymbolName);
            if (positions.Length > 0)
            {
                var layer1 = positions.FirstOrDefault(p => p.Comment == "Layer 1");
                if (layer1 != null)
                {
                    _currentTrendType = layer1.TradeType;
                    Print($"Recovered state: Trend is {_currentTrendType}");
                }
                else
                {
                    // Fallback if Layer 1 closed but others remain (unlikely with this logic, but safe to handle)
                    _currentTrendType = positions[0].TradeType;
                }
            }
        }

        protected override void OnBarClosed()
        {
            // Cooldown Logic
            if (_isCooldownActive)
            {
                if (Server.Time >= _cooldownEndTime)
                {
                    _isCooldownActive = false;
                    Print("Cooldown finished. Resuming trading.");
                }
                else
                {
                    return;
                }
            }

            // Only enter if no positions are open
            if (Positions.Count(p => p.Label == BotLabel) > 0 || PendingOrders.Count(p => p.Label == BotLabel) > 0)
                return;

            // Signal Logic
            if (Bars.Count < WmaPeriod + 2) return;

            // Use the most recently closed bar (Count - 1) and the one before it (Count - 2)
            int idx1 = Bars.Count - 1;
            int idx2 = Bars.Count - 2;

            bool isBullish = Bars.ClosePrices[idx1] > _wma.Result[idx1] && Bars.ClosePrices[idx2] > _wma.Result[idx2];
            bool isBearish = Bars.ClosePrices[idx1] < _wma.Result[idx1] && Bars.ClosePrices[idx2] < _wma.Result[idx2];

            if (isBullish)
            {
                StartTrendSequence(TradeType.Buy);
            }
            else if (isBearish)
            {
                StartTrendSequence(TradeType.Sell);
            }
        }

        protected override void OnTick()
        {
            var myPositions = Positions.FindAll(BotLabel, SymbolName);
            if (myPositions.Length == 0) return;

            // 1. Check Global Profit/Loss
            double totalNetProfit = myPositions.Sum(p => p.NetProfit);

            if (totalNetProfit >= GlobalTakeProfitAmt)
            {
                CloseAllPositions("Global Take Profit Triggered");
                return;
            }

            if (totalNetProfit <= -Math.Abs(GlobalStopLossAmt))
            {
                 CloseAllPositions("Global Stop Loss Triggered");
                 return;
            }

            // 2. Hedge Logic
            ManageHedging(myPositions);
        }

        private void StartTrendSequence(TradeType type)
        {
            _currentTrendType = type;
            double volume = Symbol.QuantityToVolumeInUnits(BaseVolumeLots);

            // Layer 1: Market Order
            // Fixed: specific named arguments or correct order: label, SL, TP, comment
            ExecuteMarketOrder(type, SymbolName, volume, BotLabel, null, null, "Layer 1");

            // Layers 2-8: Pending Orders (Pyramiding - Buy Stop / Sell Stop)
            // If Trend -> Price moves UP (Buy). We want to buy MORE at higher prices.

            double currentPrice = (type == TradeType.Buy) ? Symbol.Ask : Symbol.Bid;

            for (int i = 1; i < MaxLayers; i++)
            {
                double targetPrice;
                if (type == TradeType.Buy)
                    targetPrice = currentPrice + (LayerStepPips * i * Symbol.PipSize);
                else
                    targetPrice = currentPrice - (LayerStepPips * i * Symbol.PipSize);

                // Use Stop Orders for Pyramiding (Adding to winners)
                PlaceStopOrder(type, SymbolName, volume, targetPrice, BotLabel, null, null, null, $"Layer {i + 1}");
            }
        }

        private void ManageHedging(Position[] positions)
        {
            // Find the main trend positions (Layers)
            var trendPositions = positions.Where(p => p.TradeType == _currentTrendType).ToList();
            if (!trendPositions.Any()) return;

            // Calculate current drawdown of the Trend cluster
            // We use the first position (Layer 1) as the anchor for distance measurement
            var layer1 = trendPositions.OrderBy(p => p.EntryTime).FirstOrDefault();
            if (layer1 == null) return;

            double distancePips = 0;
            if (_currentTrendType == TradeType.Buy)
                distancePips = (layer1.EntryPrice - Symbol.Bid) / Symbol.PipSize;
            else
                distancePips = (Symbol.Ask - layer1.EntryPrice) / Symbol.PipSize;

            // Check if Hedge 1 is needed
            // Logic: If distance > HedgeStart AND we don't have Hedge 1 yet
            var hedgePositions = positions.Where(p => p.TradeType != _currentTrendType).OrderBy(p => p.EntryTime).ToList();

            if (distancePips > HedgeStartPips && hedgePositions.Count == 0)
            {
                // Open Hedge 1
                TradeType hedgeType = (_currentTrendType == TradeType.Buy) ? TradeType.Sell : TradeType.Buy;
                double hedgeVol = Symbol.QuantityToVolumeInUnits(BaseVolumeLots * HedgeVolumeMultiplier);
                ExecuteMarketOrder(hedgeType, SymbolName, hedgeVol, BotLabel, null, null, "Hedge 1");
                Print($"Hedge 1 Triggered at -{distancePips} pips");
            }

            // Check if Hedge 2 is needed (Hedge B scenario)
            // Logic: If Hedge 1 exists, but price moves FURTHER against Trend
            if (hedgePositions.Count == 1)
            {
                // If Hedge 1 triggers at 30 pips, and Hedge 2 distance is 30, triggers at 60 pips total drawdown
                if (distancePips > (HedgeStartPips + Hedge2DistancePips))
                {
                    TradeType hedgeType = (_currentTrendType == TradeType.Buy) ? TradeType.Sell : TradeType.Buy;
                    double hedgeVol = Symbol.QuantityToVolumeInUnits(BaseVolumeLots * HedgeVolumeMultiplier);
                    ExecuteMarketOrder(hedgeType, SymbolName, hedgeVol, BotLabel, null, null, "Hedge 2");
                    Print($"Hedge 2 Triggered at -{distancePips} pips");
                }
            }
        }

        private void CloseAllPositions(string reason)
        {
            Print($"Closing All: {reason}");

            foreach (var pos in Positions.FindAll(BotLabel, SymbolName))
            {
                ClosePosition(pos);
            }

            ClearPendingOrders();
            ActivateCooldown();
        }

        private void ClearPendingOrders()
        {
            foreach (var order in PendingOrders.FindAll(BotLabel, SymbolName))
            {
                CancelPendingOrder(order);
            }
        }

        private void ActivateCooldown()
        {
            _isCooldownActive = true;
            _cooldownEndTime = Server.Time.AddMinutes(CooldownMinutes);
            Print($"Cooldown active until {_cooldownEndTime}");
        }
    }
}
