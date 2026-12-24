using System;
using System.Collections.Generic;
using System.Reflection;
using TaleWorlds.GauntletUI;

namespace WorkshopMod
{
    /// <summary>
    /// 【图标·路线 B 的第一步：把我们的 TextureProvider 塞进引擎登记表】
    ///
    /// ==================== 为什么必须有这一步（2026-09-29 第二十二轮定案） ====================
    /// `TextureWidget.UpdateTextureWidget()`（反编译 `TextureWidget.cs:141-147`）靠**类型名**创建 provider：
    ///     `else if (!string.IsNullOrEmpty(TextureProviderName))`
    ///         `TextureProvider = TextureProviderFactory.CreateInstance(TextureProviderName);`
    /// 而那张「名字 → 类型」的表**只在模块加载期建一次**（`GauntletUISubModule.cs:71-72`）：
    ///     `WidgetInfo.Refresh()`  →  `CollectWidgetTypes()` + `TextureProviderFactory.RefreshProviderTypes()`
    /// 后者扫 `AppDomain.CurrentDomain.GetAssemblies()`，把每个**非抽象** `TextureProvider` 子类按 `type.Name` 登记。
    ///
    /// ⚠️⚠️ **而本 mod 的 dll 是「一包多版本加载器」延后 `Assembly.LoadFrom` 加载的**（实测日志顺序）：
    ///     加载器 dll `19.159s` → **引擎建表 `21.175s`** → 我们的 `OnSubModuleLoad` `24.565s`
    ///     ⇒ **引擎建表那一刻，我们的程序集还没进内存** ⇒ 表里没有我们的 Provider，也没有我们的自定义控件子类。
    ///
    /// 【为什么症状是「完全空白 + 零报错」】（三条全是反编译实核）
    ///   1. `CreateInstance` 查不到名字 ⇒ 只 `Debug.FailedAssert(...)` 后 `return null`
    ///      ⇒ `TextureProvider` 永远 null ⇒ `TextureWidget.OnRender` 第一行就 `return`（什么都不画）；
    ///   2. 那个 `Debug.FailedAssert` 在**发布版被编译掉**（`Debug.cs:108` 的 `[Conditional("_RGL_KEEP_ASSERTS")]`）
    ///      ⇒ **一行日志都不会有**；
    ///   3. 同一个原因，prefab 里写**自定义控件元素名**时，`WidgetFactory.CreateBuiltinWidget` 找不到类型
    ///      ⇒ **静默退回一个普通 `Widget`**（`WidgetFactory.cs:145-149`）⇒ 更是什么都不画、也不报错。
    ///   ⇒ 这就是「我们什么都看不到、日志还干净」的全部原因。
    ///
    /// 【本文件做什么】把两个 Provider **外科式塞进那张私有登记表**：
    ///     `TextureProviderFactory._textureProvidertypes`（`private static Dictionary&lt;string, Type&gt;`，
    ///       v1.3 / v1.4 反编译已核对：**同名字段、同类型**）
    ///   · **只加我们这两个键**，用索引器赋值（不用 `Add`）⇒ 不会因重名抛异常；
    ///   · **刻意不调用** `RefreshProviderTypes()` / `WidgetInfo.Refresh()` —— 它们都是 `Clear()` 后逐个 `Add()`，
    ///     若其它 mod 存在**同名** provider 就会抛异常、并把表留在半成品状态（会连累别人的图标）⇒ 风险不值得；
    ///   · 字段按「**类型**匹配」查找（不依赖字段名），抗将来改名；找不到才退而求其次调用 `WidgetInfo.Refresh()`。
    ///
    /// 【时机】`OnSubModuleLoad`（守卫之后、UIExtender 注册之前）—— 必须在任何 Movie 被解析之前。
    ///   `TextureProviderName` 的 setter（`TextureWidget.cs:36-43`）**不会重置已创建的 provider**
    ///   ⇒ 名字一定要在「第一次创建 provider」之前设好，本调用点满足。
    /// </summary>
    internal static class WorkshopModTextureProviderRegistry
    {
        private static bool _applied;

        /// <summary>幂等：多次调用只做一次。</summary>
        internal static void Apply()
        {
            if (_applied) return;
            _applied = true;

            try
            {
                Dictionary<string, Type> table = GetProviderTable();
                if (table != null)
                {
                    Register(table, typeof(WorkshopModIconButtonProvider));
                    Register(table, typeof(WorkshopModCaravanButtonProvider));
                    Register(table, typeof(WorkshopModMercenaryButtonProvider));
                    Register(table, typeof(WorkshopModCaravanPanelBackgroundProvider));
                    Register(table, typeof(WorkshopModCaravanIconInfantryProvider));
                    Register(table, typeof(WorkshopModCaravanIconCrossbowProvider));
                    Register(table, typeof(WorkshopModCaravanIconCavalryProvider));
                    Register(table, typeof(WorkshopModCaravanIconHorseArcherProvider));
                    return;
                }

                // 兜底：私有字段没找到（将来游戏版本改结构）⇒ 退回引擎自己的公开刷新入口。
                // ⚠️ 它有"重名即抛异常"的风险，所以只作为兜底，不作为首选。
                WorkshopModSubModule.LogError(
                    "[图标B] 找不到 TextureProvider 私有登记表（字段结构可能变了）⇒ 退回 WidgetInfo.Refresh() 兜底", null);
                WidgetInfo.Refresh();
                WorkshopModSubModule.LogInfo("[图标B] 已用 WidgetInfo.Refresh() 重建登记表（兜底路径）");
            }
            catch (Exception ex)
            {
                // 绝不静默：登记失败 = 图标不显示，必须留痕
                WorkshopModSubModule.LogError("[图标B] TextureProvider 登记失败（图标将不显示）", ex);
            }
        }

        /// <summary>拿到 `TextureProviderFactory` 里那张「名字 → 类型」的私有静态字典（按类型匹配，不依赖字段名）。</summary>
        private static Dictionary<string, Type> GetProviderTable()
        {
            try
            {
                FieldInfo[] fields = typeof(TextureProviderFactory).GetFields(
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                foreach (FieldInfo f in fields)
                {
                    if (f.FieldType == typeof(Dictionary<string, Type>))
                    {
                        return f.GetValue(null) as Dictionary<string, Type>;
                    }
                }
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[图标B] 读取 TextureProvider 登记表字段异常", ex);
            }
            return null;
        }

        private static void Register(Dictionary<string, Type> table, Type providerType)
        {
            try
            {
                string key = providerType.Name;      // ← 引擎就是按 type.Name 登记的
                table[key] = providerType;           // ← 索引器：重名也不抛
                bool ok = table.TryGetValue(key, out Type check) && check == providerType;
                WorkshopModSubModule.LogInfo("[图标B] 登记 TextureProvider：名字["
                    + key + "] 写入成功=" + ok
                    + "（公开=" + providerType.IsPublic + "，无参构造可创建=" + (providerType.GetConstructor(Type.EmptyTypes) != null) + "）");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[图标B] 登记 TextureProvider 失败：" + providerType.Name, ex);
            }
        }
    }
}
