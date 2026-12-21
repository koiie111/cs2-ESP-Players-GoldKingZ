using System.Drawing;
using CounterStrikeSharp.API;
using System.Globalization;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Translations;
using CounterStrikeSharp.API.Modules.Commands;

namespace ESP_Players_GoldKingZ;

public partial class MainPlugin
{
    private enum GlowTeamChoice
    {
        CounterTerrorist,
        Terrorist
    }

    private readonly Dictionary<int, SessionColors> _sessionColors = new();

    private sealed class SessionColors(uint connection)
    {
        public uint Connection { get; } = connection;
        public string? CT { get; set; }
        public string? T { get; set; }
    }

    private SessionColors? GetSessionColors(int slot, CCSPlayerController? player = null)
    {
        if (!_sessionColors.TryGetValue(slot, out var colors)) return null;
        player ??= Utilities.GetPlayerFromSlot(slot);
        if (player is { IsValid: true } && player.EntityHandle.Raw == colors.Connection) return colors;
        _sessionColors.Remove(slot);
        return null;
    }

    private static readonly string[] PresetColors =
    [
        "#00BEFF",
        "#00FFFF",
        "#00FF66",
        "#FFFF00",
        "#FF8C00",
        "#FF3030",
        "#F3005D",
        "#B347FF",
        "#FFFFFF"
    ];
    private static readonly string[] PresetButtons = Array.ConvertAll(PresetColors, hex => $"esp_color_{hex[1..]}");

    // CounterStrikeSharp keys command listeners by delegate. Each registration needs its own method.
    public HookResult OnTeamColorInput(CCSPlayerController? player, CommandInfo info) => OnColorInput(player, info);

    public HookResult OnColorInput(CCSPlayerController? player, CommandInfo info)
    {
        if (_pendingColorInputs.Count == 0 || player is not { IsValid: true }
            || !_pendingColorInputs.TryGetValue(player.Slot, out var prompt) || prompt.Timeout == null)
        {
            return HookResult.Continue;
        }

        string message = info.ArgString.Trim().Trim('"').Trim();
        if (message.Equals("cancel", StringComparison.OrdinalIgnoreCase)
            || message.Equals("!cancel", StringComparison.OrdinalIgnoreCase)
            || message.Equals("отмена", StringComparison.OrdinalIgnoreCase))
        {
            PrintColorMessage(player, "Color.Custom.Cancelled");
            ResumeEspHudAfterHex(player, prompt);
            return HookResult.Handled;
        }

        if (message.Equals("!esp", StringComparison.OrdinalIgnoreCase)
            || message.Equals("!wh", StringComparison.OrdinalIgnoreCase)
            || message.Equals("!color", StringComparison.OrdinalIgnoreCase))
        {
            CloseEspHud(player.Slot);
            return HookResult.Handled;
        }

        if (!TryReadRgb(message, out int rgb))
        {
            PrintColorMessage(player, "Color.Custom.Invalid");
            return HookResult.Handled;
        }

        ApplyGlowColor(player, prompt.Team, $"#{rgb:X6}");
        ResumeEspHudAfterHex(player, prompt);
        return HookResult.Handled;
    }

    private bool ApplyGlowColor(CCSPlayerController player, GlowTeamChoice team, string hex, bool announce = true)
    {
        if (!_runtimeActive) return false;

        int slot = player.Slot;
        bool ct = team == GlowTeamChoice.CounterTerrorist;
        var colors = GetViewerColors(slot, player);
        bool changed = (ct ? colors.CtHex : colors.THex) != hex;
        var session = GetSessionColors(slot, player);
        bool temporary;
        if (_prefs != null && _prefs.TryGetValue(slot, out var prefs))
        {
            temporary = false;
            if (ct) prefs.Glow_Color_CT = hex;
            else prefs.Glow_Color_T = hex;
            if (session != null)
            {
                if (ct) session.CT = null;
                else session.T = null;
                if (session.CT == null && session.T == null) _sessionColors.Remove(slot);
            }
        }
        else
        {
            temporary = true;
            if (session == null)
            {
                session = new SessionColors(player.EntityHandle.Raw);
                _sessionColors[slot] = session;
                Helper.DebugMessage(_prefs == null
                    ? "Using temporary ESP colors because the ClientPrefs API is unavailable."
                    : "Using temporary ESP colors because player preferences are not ready.");
            }
            if (ct) session.CT = hex;
            else session.T = hex;
        }

        if (changed) ScheduleMenuColorChange(slot, ct);
        if (announce || temporary)
        {
            string teamName = Localizer.ForPlayer(player, ct ? "Color.Hud.CT" : "Color.Hud.T");
            string key = temporary ? "Color.AppliedTemporary" : "Color.Applied";
            Helper.AdvancedPlayerPrintToChat(player, null!, Localizer.ForPlayer(player, key), teamName, hex);
        }
        return true;
    }

    private static bool TryReadRgb(string? value, out int rgb)
    {
        var hex = value.AsSpan().Trim();
        rgb = 0;
        return hex.Length == 7 && hex[0] == '#' && hex[1..].IndexOfAnyExcept("0123456789abcdefABCDEF") < 0
            && int.TryParse(hex[1..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }

    private static Color ResolveGlowColor(string? saved, string configured, out string hex)
    {
        if (!TryReadRgb(saved, out int rgb))
        {
            rgb = configured.ToColor().ToArgb() & 0xFFFFFF;
        }
        hex = $"#{rgb:X6}";
        return Color.FromArgb(unchecked((int)0xFF000000) | rgb);
    }

    private void PrintColorMessage(CCSPlayerController player, string localizationKey)
        => Helper.AdvancedPlayerPrintToChat(player, null!, Localizer.ForPlayer(player, localizationKey));
}
