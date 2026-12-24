using System;
using System.Collections.Generic;
using Bannerlord.UIExtenderEx.Attributes;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.InputSystem;
using TaleWorlds.Library;
using TaleWorlds.ScreenSystem;

namespace WorkshopMod
{
    /// <summary>「工坊护卫 · 雇佣兵」左右双栏配置面板管理器（全局层，照 Merit 募兵比例面板写法）。</summary>
    public static class WorkshopModCaravanConfigPanelManager
    {
        private const int TopLayerOrder = 1000000;
        private static GauntletLayer _layer;
        private static ConfigGlobalLayer _global;
        private static WorkshopModCaravanConfigPanelVM _vm;

        public static bool IsOpen { get { return _layer != null; } }

        public static void Open(Workshop workshop)
        {
            if (IsOpen) return;
            try
            {
                if (workshop == null)
                {
                    WorkshopModSubModule.LogError("[工坊商队] 打开雇佣兵配置面板：工坊为空", null);
                    return;
                }
                _vm = new WorkshopModCaravanConfigPanelVM(workshop);
                _layer = new GauntletLayer("WorkshopModCaravanConfigPanelLayer", TopLayerOrder, false);
                _layer.LoadMovie("WorkshopModCaravanConfigPanel", _vm);
                _layer.IsFocusLayer = true;
                _layer.InputRestrictions.SetInputRestrictions(true, InputUsageMask.All);
                _global = new ConfigGlobalLayer(_layer);
                ScreenManager.AddGlobalLayer(_global, true);
                ScreenManager.TrySetFocus(_layer);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 打开雇佣兵配置面板失败", ex);
                Cleanup();
            }
        }

        public static void Close()
        {
            if (!IsOpen) return;
            try
            {
                if (_global != null) ScreenManager.RemoveGlobalLayer(_global);
                if (_layer != null) ScreenManager.TryLoseFocus(_layer);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 关闭雇佣兵配置面板失败", ex);
            }
            finally
            {
                Cleanup();
                WorkshopModClanWorkshopMixin.NotifyCaravanChanged();
            }
        }

        private static void Cleanup()
        {
            _layer = null;
            _global = null;
            _vm = null;
        }

        private sealed class ConfigGlobalLayer : GlobalLayer
        {
            public ConfigGlobalLayer(GauntletLayer layer)
            {
                Layer = layer;
            }
        }
    }

    /// <summary>双栏配置面板 VM：左=已编入编制（行尾比例 −/+/%），右=可用雇佣兵池（筛选 + 勾选）。</summary>
    public class WorkshopModCaravanConfigPanelVM : ViewModel
    {
        private readonly Workshop _workshop;
        private Dictionary<string, int> _weights = new Dictionary<string, int>(StringComparer.Ordinal);
        private int _filter; // 0=全部 1=工坊护卫 2=原版雇佣兵
        private bool _dismissEnabled;
        private readonly MBBindingList<WorkshopModCaravanSelectedRowVM> _selectedRows = new MBBindingList<WorkshopModCaravanSelectedRowVM>();
        private readonly MBBindingList<WorkshopModCaravanPoolRowVM> _poolRows = new MBBindingList<WorkshopModCaravanPoolRowVM>();
        private string _selectedId;

        private string _titleText = "工坊护卫 · 雇佣兵配置";
        private string _subtitleText = "";
        private string _summaryText = "";
        private string _leftTotalText = "";
        private string _leftBottomText = "";
        private string _hintText = "";
        private string _rightHintText = "";
        private string _filterAllText = "全部";
        private string _filterCustomText = "工坊护卫";
        private string _filterNativeText = "原版雇佣兵";

        public WorkshopModCaravanConfigPanelVM(Workshop workshop)
        {
            _workshop = workshop;
            Reload();
        }

        [DataSourceProperty] public string TitleText { get { return _titleText; } set { if (value != _titleText) { _titleText = value; OnPropertyChanged("TitleText"); } } }
        [DataSourceProperty] public string SubtitleText { get { return _subtitleText; } set { if (value != _subtitleText) { _subtitleText = value; OnPropertyChanged("SubtitleText"); } } }
        [DataSourceProperty] public string SummaryText { get { return _summaryText; } set { if (value != _summaryText) { _summaryText = value; OnPropertyChanged("SummaryText"); } } }
        [DataSourceProperty] public string LeftTotalText { get { return _leftTotalText; } set { if (value != _leftTotalText) { _leftTotalText = value; OnPropertyChanged("LeftTotalText"); } } }
        [DataSourceProperty] public string LeftBottomText { get { return _leftBottomText; } set { if (value != _leftBottomText) { _leftBottomText = value; OnPropertyChanged("LeftBottomText"); } } }
        [DataSourceProperty] public string HintText { get { return _hintText; } set { if (value != _hintText) { _hintText = value; OnPropertyChanged("HintText"); } } }
        [DataSourceProperty] public string RightHintText { get { return _rightHintText; } set { if (value != _rightHintText) { _rightHintText = value; OnPropertyChanged("RightHintText"); } } }
        [DataSourceProperty] public string FilterAllText { get { return _filterAllText; } set { if (value != _filterAllText) { _filterAllText = value; OnPropertyChanged("FilterAllText"); } } }
        [DataSourceProperty] public string FilterCustomText { get { return _filterCustomText; } set { if (value != _filterCustomText) { _filterCustomText = value; OnPropertyChanged("FilterCustomText"); } } }
        [DataSourceProperty] public string FilterNativeText { get { return _filterNativeText; } set { if (value != _filterNativeText) { _filterNativeText = value; OnPropertyChanged("FilterNativeText"); } } }
        [DataSourceProperty] public bool DismissEnabled { get { return _dismissEnabled; } set { if (value != _dismissEnabled) { _dismissEnabled = value; OnPropertyChanged("DismissEnabled"); } } }
        [DataSourceProperty] public MBBindingList<WorkshopModCaravanSelectedRowVM> SelectedRows { get { return _selectedRows; } }
        [DataSourceProperty] public MBBindingList<WorkshopModCaravanPoolRowVM> PoolRows { get { return _poolRows; } }

        private static string IconProviderFor(WorkshopModCaravanBehavior.ConfigRowData d)
        {
            try
            {
                CharacterObject t = WorkshopModCaravanBehavior.GetMercenaryTroop(d.TroopId);
                if (t != null)
                {
                    FormationClass fc = t.DefaultFormationClass;
                    if (fc == FormationClass.Ranged) return "WorkshopModCaravanIconCrossbowProvider";
                    if (fc == FormationClass.HorseArcher) return "WorkshopModCaravanIconHorseArcherProvider";
                    if (fc == FormationClass.Cavalry) return "WorkshopModCaravanIconCavalryProvider";
                    return "WorkshopModCaravanIconInfantryProvider";
                }
            }
            catch { }
            string id = d.TroopId ?? "";
            if (id.IndexOf("crossbow", StringComparison.OrdinalIgnoreCase) >= 0) return "WorkshopModCaravanIconCrossbowProvider";
            if (id.IndexOf("cavalry", StringComparison.OrdinalIgnoreCase) >= 0) return "WorkshopModCaravanIconCavalryProvider";
            return "WorkshopModCaravanIconInfantryProvider";
        }

        private static string ShortNameFor(WorkshopModCaravanBehavior.ConfigRowData d)
        {
            try
            {
                CharacterObject t = WorkshopModCaravanBehavior.GetMercenaryTroop(d.TroopId);
                if (t != null)
                {
                    if (WorkshopModCaravanBehavior.IsCustomGuardId(d.TroopId))
                    {
                        string id = d.TroopId ?? "";
                        if (id.IndexOf("infantry", StringComparison.OrdinalIgnoreCase) >= 0) return "步战";
                        if (id.IndexOf("crossbow", StringComparison.OrdinalIgnoreCase) >= 0) return "弩手";
                        if (id.IndexOf("horsearcher", StringComparison.OrdinalIgnoreCase) >= 0) return "骑射";
                        if (id.IndexOf("cavalry", StringComparison.OrdinalIgnoreCase) >= 0) return "骑手";
                    }
                    if (t.Name != null) return t.Name.ToString();
                }
            }
            catch { }
            return d.Name ?? "?";
        }

        internal void Reload(string keepSelectedId = null)
        {
            try
            {
                _weights = WorkshopModCaravanBehavior.GetConfigWeightsClone(_workshop);
                List<WorkshopModCaravanBehavior.ConfigRowData> all = WorkshopModCaravanBehavior.GetConfigRows(_workshop);
                Dictionary<string, int> targets = WorkshopModCaravanBehavior.GetTargetCountsForUi(_workshop);
                int lv = WorkshopModCaravanBehavior.GetCaravanLevel(_workshop);
                int targetTotal = lv > 0 ? WorkshopModCaravanBehavior.GetTargetCount(lv) : 0;
                int weightSum = 0;
                foreach (KeyValuePair<string, int> kv in _weights) weightSum += kv.Value;
                MobileParty party = WorkshopModCaravanBehavior.GetCaravanParty(_workshop);
                int current = party != null ? party.MemberRoster.TotalManCount : 0;

                string selId = keepSelectedId ?? _selectedId;
                bool selFound = false;
                _selectedRows.Clear();
                _poolRows.Clear();

                List<WorkshopModCaravanBehavior.ConfigRowData> selectedData = new List<WorkshopModCaravanBehavior.ConfigRowData>();
                for (int i = 0; i < all.Count; i++) { if (all[i].Weight > 0) selectedData.Add(all[i]); }
                selectedData.Sort(delegate (WorkshopModCaravanBehavior.ConfigRowData a, WorkshopModCaravanBehavior.ConfigRowData b)
                {
                    int c = b.Weight.CompareTo(a.Weight);
                    if (c != 0) return c;
                    c = b.Tier.CompareTo(a.Tier);
                    if (c != 0) return c;
                    return string.CompareOrdinal(a.TroopId, b.TroopId);
                });
                if (selectedData.Count > 0 && !selFound)
                {
                    bool keepExists = false;
                    if (!string.IsNullOrEmpty(selId)) { for (int i = 0; i < selectedData.Count; i++) { if (selectedData[i].TroopId == selId) { keepExists = true; break; } } }
                    if (!keepExists) selId = selectedData[0].TroopId;
                }
                HashSet<string> selectedIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < selectedData.Count; i++)
                {
                    WorkshopModCaravanBehavior.ConfigRowData d = selectedData[i];
                    selectedIds.Add(d.TroopId);
                    int count;
                    if (!targets.TryGetValue(d.TroopId, out count)) count = 0;
                    int pct = weightSum > 0 ? (int)Math.Round((double)d.Weight * 100.0 / weightSum) : 0;
                    bool isSel = d.TroopId == selId;
                    if (isSel) selFound = true;
                    _selectedRows.Add(new WorkshopModCaravanSelectedRowVM(this, d, count, pct, IconProviderFor(d), isSel));
                }
                _selectedId = selFound ? selId : null;

                List<WorkshopModCaravanBehavior.ConfigRowData> poolData = new List<WorkshopModCaravanBehavior.ConfigRowData>();
                for (int i = 0; i < all.Count; i++)
                {
                    WorkshopModCaravanBehavior.ConfigRowData d = all[i];
                    if (_filter == 1 && !d.IsCustomGuard) continue;
                    if (_filter == 2 && d.IsCustomGuard) continue;
                    poolData.Add(d);
                }
                poolData.Sort(delegate (WorkshopModCaravanBehavior.ConfigRowData a, WorkshopModCaravanBehavior.ConfigRowData b)
                {
                    int c = (b.Weight > 0 ? 1 : 0).CompareTo(a.Weight > 0 ? 1 : 0);
                    if (c != 0) return c;
                    c = (b.Unlocked ? 1 : 0).CompareTo(a.Unlocked ? 1 : 0);
                    if (c != 0) return c;
                    c = b.Tier.CompareTo(a.Tier);
                    if (c != 0) return c;
                    c = (b.IsCustomGuard ? 1 : 0).CompareTo(a.IsCustomGuard ? 1 : 0);
                    if (c != 0) return c;
                    return string.CompareOrdinal(a.TroopId, b.TroopId);
                });
                for (int i = 0; i < poolData.Count; i++)
                {
                    WorkshopModCaravanBehavior.ConfigRowData d = poolData[i];
                    _poolRows.Add(new WorkshopModCaravanPoolRowVM(this, d, selectedIds.Contains(d.TroopId)));
                }

                string town = _workshop != null && _workshop.Settlement != null && _workshop.Settlement.Name != null ? _workshop.Settlement.Name.ToString() : "?";
                SubtitleText = string.Format("{0} · 工坊商队 Lv.{1}（目标 {2} 人） · 当前 {3} / {4} 人", town, lv, targetTotal, current, targetTotal);
                SummaryText = WorkshopModCaravanBehavior.GetSummaryText(_workshop);
                LeftTotalText = string.Format("合计 {0} 人 · 权重合计 {1}", targetTotal, weightSum);
                // 底部比例说明（最多列 4 种）
                List<string> parts = new List<string>();
                int shown = 0;
                for (int i = 0; i < selectedData.Count && i < 4; i++)
                {
                    WorkshopModCaravanBehavior.ConfigRowData d = selectedData[i];
                    int pct = weightSum > 0 ? (int)Math.Round((double)d.Weight * 100.0 / weightSum) : 0;
                    parts.Add(ShortNameFor(d) + " " + pct + "%");
                    shown++;
                }
                string comp = string.Join(" / ", parts.ToArray());
                if (selectedData.Count > 4) comp += string.Format(" 等{0}种", selectedData.Count);
                LeftBottomText = "当前编制：Lv." + lv + " · " + targetTotal + " 人  比例：" + (comp.Length > 0 ? comp : "（未选择，默认）");
                HintText = "点右侧兵种加入 / 移除；点左侧行，再用行尾「− / +」调权重（0 = 不选用）。改动即时写入并虚空纠正；关闭即保存。";
                RightHintText = "T4 需商队 Lv.2 解锁 ｜ T5 需商队 Lv.3 解锁";
                FilterAllText = (_filter == 0 ? "√ " : "") + "全部";
                FilterCustomText = (_filter == 1 ? "√ " : "") + "工坊护卫";
                FilterNativeText = (_filter == 2 ? "√ " : "") + "原版雇佣兵";
                DismissEnabled = WorkshopModCaravanBehavior.HasCaravanRecord(_workshop);
                OnPropertyChanged("SelectedRows");
                OnPropertyChanged("PoolRows");
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 配置面板刷新失败", ex);
            }
        }

        internal void SelectSelectedRow(WorkshopModCaravanSelectedRowVM row)
        {
            try
            {
                if (row == null) return;
                _selectedId = row.TroopId;
                for (int i = 0; i < _selectedRows.Count; i++) _selectedRows[i].SetSelected(_selectedRows[i] == row);
            }
            catch { }
        }

        internal void AdjustWeight(string troopId, int delta)
        {
            try
            {
                if (string.IsNullOrEmpty(troopId)) return;
                int w;
                _weights.TryGetValue(troopId, out w);
                w += delta;
                if (w <= 0) _weights.Remove(troopId);
                else _weights[troopId] = Math.Min(99, w);
                SaveAndReload(troopId);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 调整权重失败", ex);
            }
        }

        internal void TogglePoolTroop(WorkshopModCaravanPoolRowVM row)
        {
            try
            {
                if (row == null) return;
                if (!row.Unlocked)
                {
                    InformationManager.DisplayMessage(new InformationMessage("[工坊商队] 该兵种需要更高商队等级才解锁", Colors.Yellow));
                    return;
                }
                int w;
                _weights.TryGetValue(row.TroopId, out w);
                if (w > 0) _weights.Remove(row.TroopId);
                else _weights[row.TroopId] = 1;
                SaveAndReload(row.TroopId);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 切换兵种失败", ex);
            }
        }

        private void SaveAndReload(string keepSelectedId)
        {
            string reason;
            if (!WorkshopModCaravanBehavior.SetWeights(_workshop, _weights, out reason) && !string.IsNullOrEmpty(reason))
            {
                InformationManager.DisplayMessage(new InformationMessage("[工坊商队] " + reason, Colors.Yellow));
            }
            Reload(keepSelectedId);
            try { WorkshopModClanWorkshopMixin.NotifyCaravanChanged(); } catch { }
        }

        [DataSourceMethod] public void ExecuteFilterAll() { _filter = 0; Reload(); }
        [DataSourceMethod] public void ExecuteFilterCustom() { _filter = 1; Reload(); }
        [DataSourceMethod] public void ExecuteFilterNative() { _filter = 2; Reload(); }

        [DataSourceMethod]
        public void ExecuteResetWeights()
        {
            try
            {
                _weights.Clear();
                SaveAndReload(null);
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 恢复默认权重失败", ex);
            }
        }

        [DataSourceMethod]
        public void ExecuteDismissCaravan()
        {
            try
            {
                string reason;
                if (!WorkshopModCaravanBehavior.TryDisbandCaravan(_workshop, out reason))
                {
                    if (!string.IsNullOrEmpty(reason))
                        InformationManager.DisplayMessage(new InformationMessage("[工坊商队] " + reason, Colors.Yellow));
                    Reload();
                    return;
                }
                WorkshopModCaravanConfigPanelManager.Close();
            }
            catch (Exception ex)
            {
                WorkshopModSubModule.LogError("[工坊商队] 解散当前商队失败", ex);
            }
        }

        [DataSourceMethod]
        public void ExecuteClose()
        {
            try { WorkshopModCaravanConfigPanelManager.Close(); }
            catch (Exception ex) { WorkshopModSubModule.LogError("[工坊商队] 关闭配置面板失败", ex); }
        }
    }

    /// <summary>左栏「已编入编制」行 VM。</summary>
    public class WorkshopModCaravanSelectedRowVM : ViewModel
    {
        private readonly WorkshopModCaravanConfigPanelVM _owner;
        public string TroopId { get; private set; }
        public string Percent { get; private set; }
        [DataSourceProperty] public string NameText { get; private set; }
        [DataSourceProperty] public string TierText { get; private set; }
        [DataSourceProperty] public string CountText { get; private set; }
        [DataSourceProperty] public string PercentText { get; private set; }
        [DataSourceProperty] public string IconProviderName { get; private set; }
        private bool _isSelected;
        private string _selectedMark = "";

        public WorkshopModCaravanSelectedRowVM(WorkshopModCaravanConfigPanelVM owner, WorkshopModCaravanBehavior.ConfigRowData d, int count, int percent, string iconProvider, bool selected)
        {
            _owner = owner;
            TroopId = d.TroopId;
            NameText = d.Name ?? d.TroopId;
            TierText = "T" + d.Tier + " · " + (d.IsCustomGuard ? "工坊护卫" : "原版雇佣兵");
            CountText = count + " 人";
            PercentText = percent + "%";
            Percent = percent + "%";
            IconProviderName = iconProvider;
            _isSelected = selected;
            _selectedMark = selected ? "▶" : "";
        }

        [DataSourceProperty] public string SelectedMark { get { return _selectedMark; } }
        [DataSourceProperty] public bool IsSelected { get { return _isSelected; } set { SetSelected(value); } }

        public void SetSelected(bool v)
        {
            if (_isSelected == v) return;
            _isSelected = v;
            _selectedMark = v ? "▶" : "";
            OnPropertyChanged("IsSelected");
            OnPropertyChanged("SelectedMark");
        }

        [DataSourceMethod]
        public void ExecuteSelect()
        {
            try { if (_owner != null) _owner.SelectSelectedRow(this); } catch { }
        }

        [DataSourceMethod]
        public void ExecuteIncrease()
        {
            try { if (_owner != null) _owner.AdjustWeight(TroopId, 1); } catch { }
        }

        [DataSourceMethod]
        public void ExecuteDecrease()
        {
            try { if (_owner != null) _owner.AdjustWeight(TroopId, -1); } catch { }
        }
    }

    /// <summary>右栏「可用雇佣兵」行 VM。</summary>
    public class WorkshopModCaravanPoolRowVM : ViewModel
    {
        private readonly WorkshopModCaravanConfigPanelVM _owner;
        public string TroopId { get; private set; }
        public bool Unlocked { get; private set; }
        [DataSourceProperty] public string NameText { get; private set; }
        [DataSourceProperty] public string TierText { get; private set; }
        [DataSourceProperty] public string CheckText { get; private set; }
        private bool _isSelected;

        public WorkshopModCaravanPoolRowVM(WorkshopModCaravanConfigPanelVM owner, WorkshopModCaravanBehavior.ConfigRowData d, bool selected)
        {
            _owner = owner;
            TroopId = d.TroopId;
            Unlocked = d.Unlocked;
            NameText = d.Name ?? d.TroopId;
            if (d.Unlocked) TierText = "T" + d.Tier + " · " + (d.IsCustomGuard ? "工坊" : "原版");
            else
            {
                int need = d.Tier - 2;
                if (need < 1) need = 1;
                if (need > 3) need = 3;
                TierText = "T" + d.Tier + " · 需 Lv." + need;
            }
            _isSelected = selected;
            CheckText = selected ? "✓" : "○";
        }

        [DataSourceProperty] public bool IsSelected { get { return _isSelected; } set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged("IsSelected"); } } }

        [DataSourceMethod]
        public void ExecuteSelect()
        {
            try { if (_owner != null) _owner.TogglePoolTroop(this); } catch { }
        }
    }
}
