using System;

namespace WorkshopMod
{
    /// <summary>
    /// 工坊等级的**唯一数值出口**（改数值只改这里）。
    ///
    /// 【设计依据 · 为什么产出倍率不敢给大】
    ///   原生价格因子 `DefaultTradeItemPriceFactorModel.GetBasePriceFactor`（反编译 v1.4 `:170-182`）：
    ///       价格因子 = ( demand / (0.1*supply + 库存价值*0.04 + 2) ) ^ 0.6      （贸易品，夹在 0.1~10）
    ///   产出 ×N ⇒ 城镇稳态库存价值 ×N ⇒ 单价降到 N^-0.6 ⇒ **日收入 ∝ N^0.4**（次线性）。
    ///   而且工坊买原料会抽干城镇市场 ⇒ 原料涨价 ⇒ 真实曲线比 N^0.4 更低。
    ///   ⇒ 所以「产出倍率」(A) 只做温和递增，收益的大头放在**不受市场影响的「结算倍率」(B)** 上。
    ///   完整推导见 `内部方案文档\方案_工坊等级系统_P1规划.md` §三。
    ///
    /// 【数值表（温和版 · 维护者 2026-09-28 拍板）】
    ///   等级 1（原生）= A 1.00 / B 1.00；
    ///   满级 5     = A 1.75 / B 1.26，累计花费 16 万（工坊初始资金才 1 万 ⇒ 长期目标）。
    ///   满级实际日收入约 1.6×（悲观：市场吃掉大半）~ 2.2×（乐观：市场吸收）。
    /// </summary>
    internal static class WorkshopModLevelTable
    {
        /// <summary>最高等级（等级 1 = 原生，即未升级状态）</summary>
        public const int MaxLevel = 5;

        /// <summary>等级下限（= 原生行为，不做任何加成）</summary>
        public const int MinLevel = 1;

        /// <summary>
        /// 转换速度倍率（**杠杆 A**，挂在 `WorkshopModel.GetEffectiveConversionSpeedOfProduction`）。
        /// 索引 = 等级 - 1。等级 1 必须是 1.00（否则未升级的工坊就被改了，等于偷改原生）。
        /// </summary>
        private static readonly float[] SpeedMultipliers =
        {
            1.00f,   // Lv.1 = 原生
            1.15f,   // Lv.2
            1.32f,   // Lv.3
            1.52f,   // Lv.4
            1.75f    // Lv.5
        };

        /// <summary>
        /// 结算金额倍率（**杠杆 B**，挂在 `ProduceAnOutputToTown` 的补差上）。
        /// ⚠️ 这一项**不受城镇市场跌价影响**，是实际收益的主要来源。
        /// ⚠️ 先乘后夹：`Min(1000, floor(原价 × B))` —— **不突破原生单件 1000 金币硬顶**（维护者已定）。
        ///
        /// 【2026-09-28 维护者调档：满级 ×1.26 → ×2.40】
        ///   依据第一次实测（满级陶器店，日开支已归零）：原生日收入 572~786、等级加成只有 144~201（**仅 +25%**），
        ///   而升级总花费 160,000 ⇒ 回本 ≈1,111 天（3 年+），投入产出严重失衡。
        ///   维护者的定调是「**花费不变（保留长期目标的味道）、把收益倍率提上去**」⇒ 满级定 ×2.40：
        ///   同样基数下日加成从 ≈150 提到 ≈900，**回本周期 ≈175 天**（约半年游戏时间），可接受得多。
        ///   曲线形状（1.25 / 1.55 / 1.95 / 2.40）保持"越高级越值"的递增加速感。
        ///   完整算账（含每级回本天数）见 `内部方案文档\方案_工坊收益优化.md` §六。
        /// </summary>
        private static readonly float[] IncomeMultipliers =
        {
            1.00f,   // Lv.1 = 原生
            1.25f,   // Lv.2
            1.55f,   // Lv.3
            1.95f,   // Lv.4
            2.40f    // Lv.5（满级）
        };

        /// <summary>
        /// 升级到**下一级**的花费（从**当前等级**升到当前等级+1）。索引 = 当前等级 - 1。
        /// 例如 `UpgradeCosts[0]` = 从 Lv.1 升到 Lv.2 要 5000。
        /// ⚠️ 花费从**玩家金币**扣（`Hero.MainHero.Gold`，2026-09-28 维护者指定；见 `WorkshopModLevelBehavior.TryUpgrade`）。
        /// </summary>
        private static readonly int[] UpgradeCosts =
        {
            5000,    // Lv.1 → Lv.2
            15000,   // Lv.2 → Lv.3
            40000,   // Lv.3 → Lv.4
            100000   // Lv.4 → Lv.5
            // Lv.5 是满级，没有"升到 6 级"的花费
        };

        /// <summary>
        /// 【杠杆 H】工坊每日开支（覆盖原生 `WorkshopModel.DailyExpense`，**原生值 = 100**）。
        ///
        /// 2026-09-28 维护者实测「利润不太够」后定：**降为 0**。
        /// 依据：日开支是**固定硬成本**（100/天 = 一年 36,500），而低端产业
        /// （陶器店：每天 2 个周期、产出 4 件陶器）毛利本就薄 ⇒ 原生开支几乎吃掉全部利润。
        /// 这是"改动最小、效果最确定"的杠杆（一个数字、零补丁）。
        ///
        /// ⚠️ 全局影响 —— 名人工坊的日开支也会一起免掉（原生 `HandleDailyExpense` 对两者用同一个 `shop.Expense`）；
        ///    若要只免玩家自己的，需要补丁 `HandlePlayerWorkshopExpense`（private）。
        /// </summary>
        public const int DailyExpenseOverride = 0;

        /// <summary>把任意输入夹到合法等级区间 [MinLevel, MaxLevel]。异常输入按 1 处理。</summary>
        public static int ClampLevel(int level)
        {
            if (level < MinLevel) return MinLevel;
            if (level > MaxLevel) return MaxLevel;
            return level;
        }

        /// <summary>转换速度倍率。等级非法/异常一律按 1.0 返回（= 完全不动原生）。</summary>
        public static float GetSpeedMultiplier(int level)
        {
            int idx = ClampLevel(level) - 1;
            if (idx < 0 || idx >= SpeedMultipliers.Length) return 1.0f;
            return SpeedMultipliers[idx];
        }

        /// <summary>结算金额倍率。等级非法/异常一律按 1.0 返回（= 完全不动原生）。</summary>
        public static float GetIncomeMultiplier(int level)
        {
            int idx = ClampLevel(level) - 1;
            if (idx < 0 || idx >= IncomeMultipliers.Length) return 1.0f;
            return IncomeMultipliers[idx];
        }

        /// <summary>是否还能升级（已经是满级就 false）。</summary>
        public static bool CanUpgrade(int level)
        {
            return ClampLevel(level) < MaxLevel;
        }

        /// <summary>
        /// 从当前等级升到下一级的花费；满级返回 0。
        /// </summary>
        public static int GetUpgradeCost(int currentLevel)
        {
            int lv = ClampLevel(currentLevel);
            int idx = lv - 1;
            if (idx < 0 || idx >= UpgradeCosts.Length) return 0;   // 满级
            return UpgradeCosts[idx];
        }

        /// <summary>等级文本（给 UI / 日志用）。⚠️ 玩家可见文本禁止 Markdown 记号。</summary>
        public static string GetLevelText(int level)
        {
            return string.Format("Lv.{0}", ClampLevel(level));
        }

        /// <summary>
        /// 效果摘要文本（**日志 / 未来 tooltip 用**）。例：`产量 ×1.32 · 收益 ×1.55 · 耗料 −24%`。
        ///
        /// ⚠️「耗料 −X%」**不是另拍的参数**，而是从产量倍率**倒推**出来的：
        ///   转换速度已还原成原生 ⇒ 每天周期数 = 原生 ⇒ **原料消耗 = 原生**，而产出 ×A
        ///   ⇒ 单位产出的耗料 = `1/A` ⇒ 显示为 `−(1 − 1/A)`。
        ///   ⇒ 所以这一栏与「产量 ×A」永远自洽（改产量那一列，这里自动跟着变）。
        /// ⚠️ 2026-10-07：面板**不再用这一个长串**（满级时超出宽度被截断）⇒ 拆成下面 3 个单行方法，
        ///   由面板的 4 行分别绑定。本方法保留给日志 / 未来的工具提示。
        /// </summary>
        public static string GetEffectText(int level)
        {
            int lv = ClampLevel(level);
            return string.Format("产量 ×{0:F2} · 收益 ×{1:F2} · 耗料 −{2}%",
                GetSpeedMultiplier(lv), GetIncomeMultiplier(lv), GetConsumptionReductionPercent(lv));
        }

        /// <summary>【面板第 2 行】产量加成文本。例：`×1.75`（Lv.1 = `×1.00`）。</summary>
        public static string GetOutputBonusText(int level)
        {
            return string.Format("×{0:F2}", GetSpeedMultiplier(ClampLevel(level)));
        }

        /// <summary>【面板第 3 行】收益加成文本。例：`×2.40`（Lv.1 = `×1.00`）。</summary>
        public static string GetIncomeBonusText(int level)
        {
            return string.Format("×{0:F2}", GetIncomeMultiplier(ClampLevel(level)));
        }

        /// <summary>
        /// 【面板第 4 行】原料消耗文本。例：`−43%`（= 比原版少 43%）。
        /// Lv.1 ⇒ `−0%`（维护者 2026-10-07 定的口径：Lv.1 也显示，不特判）。
        /// ⚠️ 数值仍由 `GetConsumptionReductionPercent` 唯一提供（改产量那一列，这里自动跟着变）。
        /// </summary>
        public static string GetConsumptionReductionText(int level)
        {
            return string.Format("−{0}%", GetConsumptionReductionPercent(ClampLevel(level)));
        }

        /// <summary>
        /// 耗料降低百分比（整数百分比，四舍五入）= `(1 − 1/A) × 100`。
        /// Lv.1 ⇒ 0（原生行为，界面显示「耗料 −0%」）。
        /// 各级实测值：Lv.2 13% / Lv.3 24% / Lv.4 34% / **Lv.5 43%**。
        /// </summary>
        public static int GetConsumptionReductionPercent(int level)
        {
            float a = GetSpeedMultiplier(ClampLevel(level));
            if (a <= 0f) return 0;
            double reduce = (1.0 - 1.0 / a) * 100.0;
            if (reduce <= 0.0) return 0;
            return (int)Math.Round(reduce, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// 从当前等级升到下一级后，「实际日收益」的**粗略**预期倍率（仅供日志/提示参考，不参与结算）。
        /// 用保守模型 `A^0.4 × B`（假设市场把产出的收益吃掉大半）。
        /// </summary>
        public static float EstimateRealIncomeMultiplier(int level)
        {
            int lv = ClampLevel(level);
            double a = GetSpeedMultiplier(lv);
            double b = GetIncomeMultiplier(lv);
            return (float)(Math.Pow(a, 0.4) * b);
        }
    }
}
