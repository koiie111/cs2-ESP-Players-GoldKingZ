using System.Drawing;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API.Core;
using ESP_Players_GoldKingZ.Config;

namespace ESP_Players_GoldKingZ;

public partial class MainPlugin
{
    private sealed class ViewerColors
    {
        public string? CT;
        public string? T;
        public string DefaultCT = "";
        public string DefaultT = "";
        public Color CTColor;
        public Color TColor;
        public string CtHex = "";
        public string THex = "";
        public bool Initialized;
    }

    private sealed class TransmitPlan
    {
        public long? Version;
        public byte Team;
        public bool Hltv;
        public int CTColor;
        public int TColor;
        public readonly List<int> Add = new();
        public readonly List<int> Remove = new();
    }

    private readonly record struct TargetState(int Slot, byte Team, bool Valid, int Relay);
    private readonly record struct GlowState(int Target, int Color, int Index);
    private readonly List<TargetState> _targets = new();
    private readonly List<GlowState> _glows = new();
    private readonly List<TargetState> _nextTargets = new();
    private readonly List<GlowState> _nextGlows = new();
    private readonly Dictionary<int, ViewerColors> _viewerColors = new();
    private readonly Dictionary<int, TransmitPlan> _transmitPlans = new();
    private int _runtimeGeneration;
    private long _planVersion;
    private bool _enemyOnly;
    private bool _disableGotv;

    private ViewerColors GetViewerColors(int slot, CCSPlayerController? player = null)
    {
        if (!_viewerColors.TryGetValue(slot, out var cached))
            _viewerColors[slot] = cached = new ViewerColors();
        string? ct = null;
        string? t = null;
        if (_prefs != null && _prefs.TryGetValue(slot, out var prefs))
        {
            ct = prefs.Glow_Color_CT;
            t = prefs.Glow_Color_T;
        }
        var session = GetSessionColors(slot, player);
        ct = session?.CT ?? ct;
        t = session?.T ?? t;
        var config = Configs.Instance;
        if (!cached.Initialized || cached.CT != ct || cached.T != t
            || cached.DefaultCT != config.Glow_Color_CT || cached.DefaultT != config.Glow_Color_T)
        {
            cached.CTColor = ResolveGlowColor(ct, config.Glow_Color_CT, out cached.CtHex);
            cached.TColor = ResolveGlowColor(t, config.Glow_Color_T, out cached.THex);
            cached.CT = ct;
            cached.T = t;
            cached.DefaultCT = config.Glow_Color_CT;
            cached.DefaultT = config.Glow_Color_T;
            cached.Initialized = true;
        }
        return cached;
    }

    public Color GetViewerGlowColor(int slot, byte team)
    {
        var colors = GetViewerColors(slot);
        return team == 3 ? colors.CTColor : colors.TColor;
    }

    internal (int Ct, int T) GetGlowDemandColors(CCSPlayerController player)
    {
        var colors = GetViewerColors(player.Slot, player);
        return (colors.CTColor.ToArgb(), colors.TColor.ToArgb());
    }

    private void ScheduleMenuColorChange(int slot, bool ct)
    {
        if (_transmitPlans.TryGetValue(slot, out var plan))
        {
            // Rebuild the transmit bits on their next use. This known change is already
            // requesting a full sweep, even if CheckTransmit runs after that sweep.
            var colors = GetViewerColors(slot);
            if (ct) plan.CTColor = colors.CTColor.ToArgb();
            else plan.TColor = colors.TColor.ToArgb();
            plan.Version = -1;
        }
        ScheduleEspReconcile();
    }

    public void ForgetViewer(int slot)
    {
        _viewerColors.Remove(slot);
        _transmitPlans.Remove(slot);
    }

    public void ClearTransmitCache()
    {
        _runtimeGeneration++;
        _reconcilePending = false;
        _pendingSpawns = null;
        _viewerColors.Clear();
        _transmitPlans.Clear();
        _targets.Clear();
        _glows.Clear();
        _trackedEntities.Clear();
    }

    public void OnEspEntityDeleted(CEntityInstance entity)
    {
        uint raw = entity.EntityHandle.Raw;
        if (!_trackedEntities.Remove(raw)) return;
        ScheduleEspReconcile();
    }

    private readonly HashSet<uint> _trackedEntities = new();

    public void TrackEspEntity(CDynamicProp prop) => _trackedEntities.Add(prop.EntityHandle.Raw);

    public bool IsEspEntityAlive(CDynamicProp? prop)
        => prop != null && prop.IsValid && _trackedEntities.Contains(prop.EntityHandle.Raw);

    public void RemoveEspEntity(CDynamicProp? prop)
    {
        if (prop == null || !_trackedEntities.Remove(prop.EntityHandle.Raw)) return;
        if (prop.IsValid) prop.Remove();
    }

    private int LiveIndex(CDynamicProp? prop)
        => IsEspEntityAlive(prop) ? (int)prop!.Index : -1;

    private void CaptureTargets()
    {
        _nextTargets.Clear();
        _nextGlows.Clear();
        foreach (var entry in g_Main.Player_Data)
        {
            var data = entry.Value;
            if (data.ModelRelay == null && data.ModelGlows.Count == 0) continue;
            var player = data.Player;
            bool valid = player != null && player.IsValid;
            byte team = valid ? player!.Get_CCSPlayerController_ControlledBot()?.TeamNum ?? (byte)0 : (byte)0;
            int target = _nextTargets.Count;
            _nextTargets.Add(new TargetState(entry.Key, team, valid, LiveIndex(data.ModelRelay)));
            foreach (var glow in data.ModelGlows)
            {
                int index = LiveIndex(glow.Value);
                if (index >= 0) _nextGlows.Add(new GlowState(target, glow.Key, index));
            }
        }
        if (!_targets.SequenceEqual(_nextTargets) || !_glows.SequenceEqual(_nextGlows)
            || _enemyOnly != Configs.Instance.ShowOnlyEnemyTeam || _disableGotv != Configs.Instance.DisableGlowOnGOTV)
        {
            _targets.Clear();
            _targets.AddRange(_nextTargets);
            _glows.Clear();
            _glows.AddRange(_nextGlows);
            _enemyOnly = Configs.Instance.ShowOnlyEnemyTeam;
            _disableGotv = Configs.Instance.DisableGlowOnGOTV;
            _planVersion++;
        }
    }

    private bool HideTarget(TargetState target, int slot, byte team, bool hltv)
        => (hltv && _disableGotv) || target.Slot == slot || !target.Valid
            || (_enemyOnly && (team == 2 || team == 3) && target.Team == team);

    private void ApplyTransmitPlans(CCheckTransmitInfoList infos)
    {
        if (_trackedEntities.Count == 0 || infos.Count == 0) return;
        // Sample native target state once per callback, including bot takeover and team changes.
        CaptureTargets();
        if (_glows.Count == 0 && !_targets.Any(t => t.Relay >= 0)) return;
        int count = infos.Count;
        for (int i = 0; i < count; i++)
        {
            var (info, viewer) = infos[i];
            if (viewer == null || !viewer.IsValid) continue;
            int slot = viewer.Slot;
            byte team = viewer.TeamNum;
            bool hltv = viewer.IsHLTV;
            var colors = GetViewerColors(slot, viewer);
            int ct = colors.CTColor.ToArgb();
            int t = colors.TColor.ToArgb();
            if (!_transmitPlans.TryGetValue(slot, out var plan))
                _transmitPlans[slot] = plan = new TransmitPlan();
            bool viewerChanged = plan.Team != team || plan.Hltv != hltv || plan.CTColor != ct || plan.TColor != t;
            if (plan.Version != _planVersion || viewerChanged)
            {
                // Provider loads and unannounced viewer team changes can select a glow that
                // was absent when the last sweep calculated demand.
                if (plan.Version.HasValue && viewerChanged)
                    ScheduleEspReconcile();
                plan.Add.Clear();
                plan.Remove.Clear();
                plan.Team = team;
                plan.Hltv = hltv;
                plan.CTColor = ct;
                plan.TColor = t;
                foreach (var target in _targets)
                {
                    if (target.Relay < 0) continue;
                    (HideTarget(target, slot, team, hltv) ? plan.Remove : plan.Add).Add(target.Relay);
                }
                foreach (var glow in _glows)
                {
                    var target = _targets[glow.Target];
                    bool hide = HideTarget(target, slot, team, hltv) || glow.Color != (target.Team == 3 ? ct : t);
                    (hide ? plan.Remove : plan.Add).Add(glow.Index);
                }
                plan.Version = _planVersion;
            }
            foreach (int index in CollectionsMarshal.AsSpan(plan.Remove)) info.TransmitEntities.Remove(index);
            foreach (int index in CollectionsMarshal.AsSpan(plan.Add)) info.TransmitEntities.Add(index);
        }
    }
}
