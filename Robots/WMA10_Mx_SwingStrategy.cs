// 文件: Robots/WMA10_Mx_SwingStrategy_FixLot_StrictGrid_BE.cs
using cAlgo.API;
using cAlgo.API.Internals;
using cAlgo.API.Indicators;
using System;
using System.Collections.Generic;

namespace cAlgo.Robots
{
    public enum SignalMode
    {
        Normal,   // 两根在上买 / 两根在下卖
        Reversed  // 两根在上卖 / 两根在下买
    }

    public enum TpSlMode
    {
        Auto,     // 摆动位自动 TP/SL
        Manual    // 手动设定 pips
    }

    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class WMA10_Mx_SwingStrategy : Robot
    {
        // -------- 交易与风控参数 --------
        [Parameter("Lot Size (in lots)", DefaultValue = 0.1)]
        public double LotSize { get; set; }

        [Parameter("TP Mode", DefaultValue = TpSlMode.Auto)]
        public TpSlMode TpSlMode { get; set; }

        [Parameter("Manual TP (pips)", DefaultValue = 30, MinValue = 1)]
        public int ManualTpPips { get; set; }

        [Parameter("Manual SL (pips)", DefaultValue = 30, MinValue = 1)]
        public int ManualSlPips { get; set; }

        [Parameter("Max TP (in pips)", DefaultValue = 100, MinValue = 1)]
        public int MaxTpPips { get; set; }

        [Parameter("Max SL (in pips)", DefaultValue = 60, MinValue = 1)]
        public int MaxSlPips { get; set; }

        [Parameter("Min Swing Pips (Auto mode)", DefaultValue = 5, MinValue = 1)]
        public int MinSwingPips { get; set; }

        [Parameter("Max SL % of TP", DefaultValue = 150, MinValue = 1)] // 默认更新为 150
        public double MaxSlPercentOfTp { get; set; }

        [Parameter("Swing Search Depth", DefaultValue = 100, MinValue = 10)]
        public int SwingSearchDepth { get; set; }

        [Parameter("Bars Timeframe", DefaultValue = "Minute2")]
        public TimeFrame BarsTimeFrame { get; set; } // M1..M5，默认 M2

        [Parameter("Signal Mode", DefaultValue = SignalMode.Normal)]
        public SignalMode SignalMode { get; set; }

        [Parameter("Allow Multiple Positions", DefaultValue = false)]
        public bool AllowMultiplePositions { get; set; }

        [Parameter("Max Open Positions (if allowed)", DefaultValue = 5, MinValue = 1)]
        public int MaxOpenPositions { get; set; }

        [Parameter("Reuse Signal Bars", DefaultValue = false)]
        public bool ReuseSignalBars { get; set; }

        [Parameter("BE Trigger % of TP", DefaultValue = 75, MinValue = 1, MaxValue = 100)]
        public double BeTriggerPercent { get; set; }

        [Parameter("BE Offset (pips)", DefaultValue = 5, MinValue = 0)]
        public int BeOffsetPips { get; set; }

        // -------- 会话与调试 --------
        [Parameter("Session Start Hour (MYT)", DefaultValue = 0, MinValue = 0, MaxValue = 23)]
        public int SessionStartHour { get; set; }

        [Parameter("Session Start Minute (MYT)", DefaultValue = 0, MinValue = 0, MaxValue = 59)]
        public int SessionStartMinute { get; set; }

        [Parameter("Session End Hour (MYT)", DefaultValue = 23, MinValue = 0, MaxValue = 23)]
        public int SessionEndHour { get; set; }

        [Parameter("Session End Minute (MYT)", DefaultValue = 59, MinValue = 0, MaxValue = 59)]
        public int SessionEndMinute { get; set; }

        [Parameter("Debug Mode", DefaultValue = true)]
        public bool DebugMode { get; set; }

        // -------- 内部状态 --------
        private const string Label = "WMA10_Mx";
        private WeightedMovingAverage _wma;
        private Bars _bars;

        // 仅在 ReuseSignalBars=false 时使用
        private HashSet<long> _usedSignalBars;  // key: bar.OpenTime.Ticks（更稳妥）

        protected override void OnStart()
        {
            // 仅做 M1..M5 安全限制
            if (!(BarsTimeFrame == TimeFrame.Minute || BarsTimeFrame == TimeFrame.Minute2 ||
                  BarsTimeFrame == TimeFrame.Minute3 || BarsTimeFrame == TimeFrame.Minute4 ||
                  BarsTimeFrame == TimeFrame.Minute5))
            {
                Print("[WARN] BarsTimeFrame 非 M1..M5，强制改为 M2。");
                BarsTimeFrame = TimeFrame.Minute2;
            }

            _bars = MarketData.GetBars(BarsTimeFrame);
            while (_bars.Count < SwingSearchDepth + 2)
                Sleep(200);

            _wma = Indicators.WeightedMovingAverage(_bars.ClosePrices, 10);
            _bars.BarClosed += OnBarClosed;

            _usedSignalBars = new HashSet<long>();

            Print("[INFO] Bars ready: {0} ({1}). cBot running.", _bars.Count, BarsTimeFrame);
        }

        private void OnBarClosed(BarClosedEventArgs _)
        {
            if (_bars.Count < 5)
                return;

            // 会话过滤（MYT = UTC+8）
            var mytNow = Server.TimeInUtc.AddHours(8);
            var start = new TimeSpan(SessionStartHour, SessionStartMinute, 0);
            var end = new TimeSpan(SessionEndHour, SessionEndMinute, 0);
            var tod = mytNow.TimeOfDay;
            if (tod < start || tod > end)
                return;

            // 多仓/限仓控制
            int openCount = CountOpenPositionsForSymbol();
            if (!AllowMultiplePositions && openCount > 0)
                return;
            if (AllowMultiplePositions && openCount >= MaxOpenPositions)
                return;

            int idx = _bars.Count - 1;          // 刚关闭的 K 索引
            int prevIdx = idx - 1;              // 用于信号判定的上一根
            int prev2Idx = idx - 2;

            double c1 = _bars.ClosePrices[prevIdx];
            double c2 = _bars.ClosePrices[prev2Idx];
            double w1 = _wma.Result[prevIdx];
            double w2 = _wma.Result[prev2Idx];

            // 信号模式
            bool upUp = (c1 > w1 && c2 > w2);
            bool downDown = (c1 < w1 && c2 < w2);

            TradeType? signal = null;
            if (SignalMode == SignalMode.Normal)
            {
                if (upUp) signal = TradeType.Buy;
                else if (downDown) signal = TradeType.Sell;
            }
            else // Reversed
            {
                if (upUp) signal = TradeType.Sell;
                else if (downDown) signal = TradeType.Buy;
            }

            if (signal == null)
            {
                if (DebugMode) Print("[DEBUG] No signal @ {0} | c1={1}, w1={2}, c2={3}, w2={4}", _bars.OpenTimes[prevIdx], c1, w1, c2, w2);
                return;
            }

            // 不重用已用过的信号 K
            long barKey = _bars.OpenTimes[prevIdx].Ticks;
            if (!ReuseSignalBars && _usedSignalBars.Contains(barKey))
            {
                if (DebugMode) Print("[DEBUG] Signal bar reused blocked: {0}", _bars.OpenTimes[prevIdx]);
                return;
            }

            if (DebugMode) Print("[SIGNAL] {0} @ bar {1} (time={2}, close={3})", signal, prevIdx, _bars.OpenTimes[prevIdx], c1);

            bool ok = ExecuteTrade(signal.Value, prevIdx);
            if (ok && !ReuseSignalBars)
                _usedSignalBars.Add(barKey);
        }

        protected override void OnTick()
        {
            // 后台常开：BE & 半残风控（仅 SL 或仅 TP 则强平）
            foreach (var pos in Positions)
            {
                if (pos.SymbolName != SymbolName || pos.Label != Label)
                    continue;

                // 若仅单侧保护，强制平仓（避免“半残保护”）
                bool hasTP = pos.TakeProfit.HasValue;
                bool hasSL = pos.StopLoss.HasValue;
                if (hasTP ^ hasSL) // 仅有其一
                {
                    // 关闭原因：避免无对称保护
                    ClosePosition(pos);
                    if (DebugMode) Print("[SAFETY] Closed half-protected position (only {0})", hasTP ? "TP" : "SL");
                    continue;
                }

                // BE 逻辑
                if (hasTP && hasSL) // 只在已设置 TP/SL 的仓位上评估
                {
                    double tpPips = Math.Abs((pos.TakeProfit.Value - pos.EntryPrice) / Symbol.PipSize);
                    if (tpPips <= 0)
                        continue;

                    double triggerPips = tpPips * (BeTriggerPercent / 100.0);
                    double profitPips = pos.Pips;

                    if (profitPips >= triggerPips)
                    {
                        double beSlPrice = (pos.TradeType == TradeType.Buy)
                            ? pos.EntryPrice + BeOffsetPips * Symbol.PipSize
                            : pos.EntryPrice - BeOffsetPips * Symbol.PipSize;

                        // 仅在“改善”SL 时更新，避免来回写
                        if ((pos.TradeType == TradeType.Buy && (!pos.StopLoss.HasValue || beSlPrice > pos.StopLoss.Value)) ||
                            (pos.TradeType == TradeType.Sell && (!pos.StopLoss.HasValue || beSlPrice < pos.StopLoss.Value)))
                        {
                            ModifyPosition(pos, beSlPrice, pos.TakeProfit.Value);
                            if (DebugMode) Print("[BE] Move SL to {0} (offset {1}p) on {2}", beSlPrice, BeOffsetPips, pos.Id);
                        }
                    }
                }
            }
        }

        private bool ExecuteTrade(TradeType type, int entryBarIndex)
        {
            double entryRef = _bars.ClosePrices[entryBarIndex];

            double finalTpPips;
            double finalSlPips;

            if (TpSlMode == TpSlMode.Auto)
            {
                double minPriceDist = MinSwingPips * Symbol.PipSize;
                double tpPrice, slPrice;

                if (type == TradeType.Buy)
                {
                    tpPrice = FindNearestSwingHighShadow(_bars, entryBarIndex, entryRef, minPriceDist);
                    slPrice = FindNearestSwingLowEntity(_bars, entryBarIndex, entryRef, minPriceDist);
                }
                else
                {
                    tpPrice = FindNearestSwingLowShadow(_bars, entryBarIndex, entryRef, minPriceDist);
                    slPrice = FindNearestSwingHighEntity(_bars, entryBarIndex, entryRef, minPriceDist);
                }

                // Fallback Logic: If no swing found, use Manual Fixed Pips
                if (double.IsNaN(tpPrice) || double.IsNaN(slPrice))
                {
                    if (DebugMode) Print("[DEBUG] Auto Swing failed (No valid swing > {0} pips found). Fallback to Manual.", MinSwingPips);
                    finalTpPips = ManualTpPips;
                    finalSlPips = ManualSlPips;
                }
                else
                {
                    double tpPips = Math.Abs(tpPrice - entryRef) / Symbol.PipSize;
                    double slPips = Math.Abs(slPrice - entryRef) / Symbol.PipSize;

                    // Note: MinSwingPips check is already done inside finder, but we double check or clamp here.
                    finalTpPips = Math.Min(tpPips, MaxTpPips);
                    finalSlPips = Math.Min(slPips, MaxSlPips);
                }
            }
            else // Manual
            {
                finalTpPips = ManualTpPips;
                finalSlPips = ManualSlPips;
            }

            if (finalTpPips <= 0 || finalSlPips <= 0)
            {
                if (DebugMode) Print("[DEBUG] Invalid TP/SL: TP={0}, SL={1}", finalTpPips, finalSlPips);
                return false;
            }

            double ratio = (finalSlPips / finalTpPips) * 100.0;
            if (ratio > MaxSlPercentOfTp)
            {
                if (DebugMode) Print("[DEBUG] Skipped: SL/TP={0:0.0}% > {1}%", ratio, MaxSlPercentOfTp);
                return false;
            }

            // 严格 LOTSIZE：只能精确表示；不可表示则拒单
            string reason;
            long units = GetExactUnitsOrZero_O1(LotSize, out reason);
            if (units <= 0)
            {
                Print("[OPEN-BLOCKED] {0} lots not tradable on {1}: {2}", LotSize, SymbolName, reason);
                return false;
            }

            var res = ExecuteMarketOrder(type, SymbolName, units, Label, finalSlPips, finalTpPips);
            if (res.IsSuccessful)
            {
                if (DebugMode)
                {
                    double tpPriceAssigned = (type == TradeType.Buy)
                        ? entryRef + finalTpPips * Symbol.PipSize
                        : entryRef - finalTpPips * Symbol.PipSize;
                    double slPriceAssigned = (type == TradeType.Buy)
                        ? entryRef - finalSlPips * Symbol.PipSize
                        : entryRef + finalSlPips * Symbol.PipSize;

                    Print("[TRADE] {0} @ {1}, TP={2} ({3:0.0}p), SL={4} ({5:0.0}p)",
                        type, entryRef, tpPriceAssigned, finalTpPips, slPriceAssigned, finalSlPips);
                }
                return true;
            }
            else
            {
                Print("[ERROR] Trade failed: {0}", res.Error);
                return false;
            }
        }

        private int CountOpenPositionsForSymbol()
        {
            int count = 0;
            foreach (var p in Positions)
            {
                if (p.SymbolName == SymbolName && p.Label == Label)
                    count++;
            }
            return count;
        }

        // 严格 LOTSIZE：只能精确表示；不可表示则拒单
        private long GetExactUnitsOrZero_O1(double lots, out string reason)
        {
            reason = "";
            if (lots <= 0)
            {
                reason = "requested lots <= 0";
                return 0;
            }

            const double EPS = 1e-8; // 仅容浮点误差
            long minU = Symbol.VolumeMin;
            long maxU = Symbol.VolumeMax;
            long stepU = Math.Max(1, Symbol.VolumeStep);

            double targetU = Symbol.QuantityToVolumeInUnits(lots);
            double kReal = (targetU - minU) / stepU;
            long kNearest = (long)Math.Round(kReal);
            long u = minU + kNearest * stepU;

            if (u < minU || u > maxU)
            {
                reason = "mapped units out of range";
                return 0;
            }

            double lotsBack = Symbol.VolumeInUnitsToQuantity(u);
            if (Math.Abs(lotsBack - lots) <= EPS) return u;

            reason = $"not aligned to broker step (min={Symbol.VolumeInUnitsToQuantity(minU):0.###}, step≈{Symbol.VolumeInUnitsToQuantity(stepU):0.###})";
            return 0;
        }

        // ===== 最近实体Swing函数 (SL) =====
        private double FindNearestSwingHighEntity(Bars bars, int lastClosedIndex, double refPrice, double minPriceDist)
        {
            // why: 以实体高点比邻近两根更高作为摆动高（稳健）
            for (int i = lastClosedIndex - 1; i >= Math.Max(1, lastClosedIndex - SwingSearchDepth); i--)
            {
                double currentEntityHigh = Math.Max(bars.OpenPrices[i], bars.ClosePrices[i]);
                double prevEntityHigh = Math.Max(bars.OpenPrices[i - 1], bars.ClosePrices[i - 1]);
                double nextEntityHigh = Math.Max(bars.OpenPrices[i + 1], bars.ClosePrices[i + 1]);

                if (currentEntityHigh > prevEntityHigh && currentEntityHigh > nextEntityHigh)
                {
                    // Filter: Must be far enough
                    if (Math.Abs(currentEntityHigh - refPrice) >= minPriceDist)
                        return currentEntityHigh;
                }
            }
            return double.NaN;
        }

        private double FindNearestSwingLowEntity(Bars bars, int lastClosedIndex, double refPrice, double minPriceDist)
        {
            for (int i = lastClosedIndex - 1; i >= Math.Max(1, lastClosedIndex - SwingSearchDepth); i--)
            {
                double currentEntityLow = Math.Min(bars.OpenPrices[i], bars.ClosePrices[i]);
                double prevEntityLow = Math.Min(bars.OpenPrices[i - 1], bars.ClosePrices[i - 1]);
                double nextEntityLow = Math.Min(bars.OpenPrices[i + 1], bars.ClosePrices[i + 1]);

                if (currentEntityLow < prevEntityLow && currentEntityLow < nextEntityLow)
                {
                    if (Math.Abs(currentEntityLow - refPrice) >= minPriceDist)
                        return currentEntityLow;
                }
            }
            return double.NaN;
        }

        // ===== 最近影线Swing函数 (TP) =====
        private double FindNearestSwingHighShadow(Bars bars, int lastClosedIndex, double refPrice, double minPriceDist)
        {
            for (int i = lastClosedIndex - 1; i >= Math.Max(1, lastClosedIndex - SwingSearchDepth); i--)
            {
                if (bars.HighPrices[i] > bars.HighPrices[i - 1] && bars.HighPrices[i] > bars.HighPrices[i + 1])
                {
                    if (Math.Abs(bars.HighPrices[i] - refPrice) >= minPriceDist)
                        return bars.HighPrices[i];
                }
            }
            return double.NaN;
        }

        private double FindNearestSwingLowShadow(Bars bars, int lastClosedIndex, double refPrice, double minPriceDist)
        {
            for (int i = lastClosedIndex - 1; i >= Math.Max(1, lastClosedIndex - SwingSearchDepth); i--)
            {
                if (bars.LowPrices[i] < bars.LowPrices[i - 1] && bars.LowPrices[i] < bars.LowPrices[i + 1])
                {
                    if (Math.Abs(bars.LowPrices[i] - refPrice) >= minPriceDist)
                        return bars.LowPrices[i];
                }
            }
            return double.NaN;
        }
    }
}
