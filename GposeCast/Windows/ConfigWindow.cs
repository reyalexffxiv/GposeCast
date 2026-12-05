using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace GposeCast.Windows;

/// <summary>
/// Settings window with a compact section navigator and responsibility-based pages.
/// </summary>
public sealed class ConfigWindow : Window, IDisposable
{
    private readonly Configuration configuration;
    private readonly ResolutionSettingsSection resolutionSettings;
    private SettingsPage selectedPage = SettingsPage.General;

    /// <summary>Creates the configuration window.</summary>
    public ConfigWindow(Plugin plugin) : base("Gpose Cast Settings###GposeCastConfig")
    {
        Size = new Vector2(620, 500);
        SizeCondition = ImGuiCond.FirstUseEver;
        configuration = plugin.Configuration;
        resolutionSettings = new ResolutionSettingsSection(
            plugin.Configuration,
            plugin.ResolutionManager,
            plugin.ResolutionHotkey);
    }

    /// <summary>No unmanaged UI resources are owned by this window.</summary>
    public void Dispose() { }

    /// <inheritdoc />
    public override void Draw()
    {
        var navWidth = 138f * ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;

        if (ImGui.BeginChild("##GposeCastSettingsNavigation", new Vector2(navWidth, 0), false))
            DrawNavigation();
        ImGui.EndChild();

        ImGui.SameLine(0, spacing);

        if (ImGui.BeginChild("##GposeCastSettingsContent", Vector2.Zero, false))
        {
            switch (selectedPage)
            {
                case SettingsPage.General:
                    DrawGeneralSettings();
                    break;
                case SettingsPage.Cast:
                    DrawCastSettings();
                    break;
                case SettingsPage.Resolution:
                    DrawResolutionSettings();
                    break;
            }
        }
        ImGui.EndChild();
    }

    private void DrawNavigation()
    {
        ImGui.TextDisabled("Settings");
        ImGui.Separator();
        DrawPageSelector("General", SettingsPage.General);
        DrawPageSelector("Cast", SettingsPage.Cast);
        DrawPageSelector("Resolution", SettingsPage.Resolution);
    }

    private void DrawPageSelector(string label, SettingsPage page)
    {
        if (ImGui.Selectable(label, selectedPage == page))
            selectedPage = page;
    }

    private void DrawGeneralSettings()
    {
        DrawPageHeader("General", "Window and GPose workflow preferences.");

        DrawCheckbox("Auto-open in GPose", nameof(Configuration.AutoOpenInGpose), configuration.AutoOpenInGpose, value => configuration.AutoOpenInGpose = value);
        DrawCheckbox("Show peepo mascot", nameof(Configuration.ShowMascot), configuration.ShowMascot, value => configuration.ShowMascot = value);

        ImGui.Spacing();
        ImGui.TextDisabled("Gpose Cast is GPose-scoped. Hidden actors and imported temporary actors are restored or removed when GPose ends or the plugin unloads.");
    }

    private void DrawCastSettings()
    {
        DrawPageHeader("Cast");

        DrawCheckbox("Players only by default", nameof(Configuration.PlayersOnly), configuration.PlayersOnly, value => configuration.PlayersOnly = value);
        DrawCheckbox("Include unnamed actors", nameof(Configuration.IncludeUnnamed), configuration.IncludeUnnamed, value => configuration.IncludeUnnamed = value);

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        DrawCheckbox("Keep self visible", nameof(Configuration.KeepSelfVisible), configuration.KeepSelfVisible, value => configuration.KeepSelfVisible = value);
        DrawCheckbox("Auto-hide new arrivals", nameof(Configuration.AutoHideNewArrivals), configuration.AutoHideNewArrivals, value => configuration.AutoHideNewArrivals = value);
        DrawCheckbox("Clear emote effects when isolating", nameof(Configuration.ClearEmoteVfxOnIsolation), configuration.ClearEmoteVfxOnIsolation, value => configuration.ClearEmoteVfxOnIsolation = value);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Attempts to clear lingering emote VFX, such as glowsticks, using a local idle animation before hiding non-picked players, then periodically repeats the scrub while they stay hidden.");

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextColored(new Vector4(1f, 0.75f, 0.35f, 1f), "Optional non-player hiding");
        DrawCheckbox("Enable optional NPC/pet hiding", nameof(Configuration.AllowExperimentalNonPlayerHiding), configuration.AllowExperimentalNonPlayerHiding, value => configuration.AllowExperimentalNonPlayerHiding = value);

        using (ImRaii.Disabled(!configuration.AllowExperimentalNonPlayerHiding))
        {
            DrawCheckbox("Hide NPCs", nameof(Configuration.HideNpcs), configuration.HideNpcs, value => configuration.HideNpcs = value);
            DrawCheckbox("Hide minions and pets", nameof(Configuration.HideMinionsAndPets), configuration.HideMinionsAndPets, value => configuration.HideMinionsAndPets = value);
        }
    }

    private void DrawResolutionSettings()
    {
        DrawPageHeader("Resolution", "Hi-Res capture target and toggle shortcut.");
        resolutionSettings.Draw();
    }

    private static void DrawPageHeader(string title, string? description = null)
    {
        ImGui.TextUnformatted(title);
        if (!string.IsNullOrWhiteSpace(description))
            ImGui.TextDisabled(description);
        ImGui.Separator();
        ImGui.Spacing();
    }

    /// <summary>Draws a persisted checkbox and saves immediately when it changes.</summary>
    private void DrawCheckbox(string label, string id, bool value, Action<bool> setter)
    {
        var temp = value;
        if (ImGui.Checkbox($"{label}##{id}", ref temp))
        {
            setter(temp);
            configuration.Save();
        }
    }

    private enum SettingsPage
    {
        General,
        Cast,
        Resolution,
    }
}
