using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using GposeCast.Models;
using GposeCast.Services;

namespace GposeCast.Windows;

/// <summary>
/// Settings-window presentation for the existing Resolution Manager state machine.
/// </summary>
/// <remarks>
/// This class owns only transient selector UI state. Resolution ownership, recovery,
/// hotkey handling, and restore behavior remain in the existing services.
/// </remarks>
internal sealed class ResolutionSettingsSection
{
    private const float ResolutionFormWidth = 460f;

    private static readonly ResolutionPreset[] ResolutionPresets =
    {
        new(2560, 1440, "2560 × 1440  (QHD)"),
        new(2816, 1584, "2816 × 1584"),
        new(3072, 1728, "3072 × 1728"),
        new(3200, 1800, "3200 × 1800"),
        new(3328, 1872, "3328 × 1872"),
        new(3840, 2160, "3840 × 2160  (4K)"),
        new(5120, 2880, "5120 × 2880  (5K)"),
        new(5760, 3240, "5760 × 3240  (6K)"),
        new(0, 0, "Custom..."),
    };

    private readonly Configuration configuration;
    private readonly ResolutionManagerService manager;
    private readonly ResolutionHotkeyService hotkey;

    private int selectedResolutionPreset;
    private int customResolutionWidth;
    private int customResolutionHeight;

    public ResolutionSettingsSection(
        Configuration configuration,
        ResolutionManagerService manager,
        ResolutionHotkeyService hotkey)
    {
        this.configuration = configuration;
        this.manager = manager;
        this.hotkey = hotkey;

        customResolutionWidth = Math.Clamp(
            configuration.HiResWidth,
            ResolutionManagerService.MinimumDimension,
            ResolutionManagerService.MaximumDimension);
        customResolutionHeight = Math.Clamp(
            configuration.HiResHeight,
            ResolutionManagerService.MinimumDimension,
            ResolutionManagerService.MaximumDimension);
        selectedResolutionPreset = FindResolutionPreset(customResolutionWidth, customResolutionHeight);
    }

    /// <summary>Draws Resolution Manager controls inside the plugin settings window.</summary>
    public void Draw()
    {
        DrawResolutionState();

        ImGui.Spacing();
        ImGui.TextUnformatted("Hi-Res resolution");

        var beforeWidth = customResolutionWidth;
        var beforeHeight = customResolutionHeight;
        DrawResolutionSelector(
            "Resolution",
            BuildResolutionPresetLabels(),
            ref selectedResolutionPreset,
            ref customResolutionWidth,
            ref customResolutionHeight);

        if (customResolutionWidth != beforeWidth || customResolutionHeight != beforeHeight)
        {
            configuration.HiResWidth = customResolutionWidth;
            configuration.HiResHeight = customResolutionHeight;
            configuration.Save();
        }

        var target = new ResolutionSize(customResolutionWidth, customResolutionHeight);
        DrawResolutionLoadWarning(target);

        if (manager.CurrentDisplayMode == FfxivDisplayMode.FullScreen)
        {
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f),
                "⚠ Full Screen is not supported. Use Borderless Windowed or Windowed.");
        }

        ImGui.Spacing();
        DrawResolutionHotkeyPicker();

        DrawStatus(manager.StatusMessage, manager.StatusIsError, manager.IsBusy);
    }

    private void DrawResolutionHotkeyPicker()
    {
        ImGui.TextUnformatted("Toggle key");
        var label = hotkey.IsPicking ? "Press a key..." : hotkey.BindingLabel;
        var formWidth = GetFormWidth();
        var clearWidth = 52f * ImGuiHelpers.GlobalScale;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var pickerWidth = Math.Max(100f * ImGuiHelpers.GlobalScale, formWidth - clearWidth - spacing);

        if (ImGui.Button($"{label}##HiResToggleKey", new Vector2(pickerWidth, 0)))
        {
            if (hotkey.IsPicking)
                hotkey.CancelPicking();
            else
                hotkey.BeginPicking();
        }
        DrawTooltip(hotkey.IsPicking
            ? "Press the shortcut you want. Esc cancels; Backspace/Delete clears it."
            : "Set a GPose-only shortcut that toggles the selected Hi-Res resolution on/off. Choose a key not already used by Brio, KtisisPyon, ReShade, or another plugin.");

        ImGui.SameLine();
        using (ImRaii.Disabled(hotkey.IsPicking && configuration.HiResToggleKey <= 0))
        {
            if (ImGui.Button("Clear", new Vector2(clearWidth, 0)))
                hotkey.ClearBinding();
        }
    }

    private void DrawResolutionState()
    {
        ImGui.TextUnformatted("Display mode");
        ImGui.TextColored(new Vector4(0.55f, 0.8f, 1f, 1f), DisplayModeLabel(manager.CurrentDisplayMode));

        ImGui.TextUnformatted("Current render resolution");
        if (manager.CurrentResolution is { } currentResolution)
            ImGui.TextColored(new Vector4(0.4f, 1f, 0.6f, 1f), currentResolution.ToString());
        else
            ImGui.TextDisabled("Waiting for FFXIV graphics device...");

        ImGui.TextUnformatted("Windows desktop resolution");
        if (manager.CurrentDesktopResolution is { } desktopResolution)
            ImGui.TextColored(new Vector4(0.4f, 1f, 0.6f, 1f), desktopResolution.ToString());
        else
            ImGui.TextDisabled("Waiting for Windows display-mode readback...");

        ImGui.TextUnformatted("Game window client area");
        if (manager.CurrentWindowClientArea is { } clientResolution)
            ImGui.TextColored(new Vector4(0.4f, 1f, 0.6f, 1f), clientResolution.ToString());
        else
            ImGui.TextDisabled("Waiting for Windows client-area readback...");
    }

    private void DrawResolutionSelector(
        string idPrefix,
        string[] labels,
        ref int selectedPreset,
        ref int width,
        ref int height)
    {
        var formWidth = GetFormWidth();
        ImGui.SetNextItemWidth(formWidth);
        if (ImGui.Combo($"##GposeCast{idPrefix}Preset", ref selectedPreset, labels, labels.Length))
        {
            var selected = ResolutionPresets[selectedPreset];
            if (selected.Width > 0 && selected.Height > 0)
            {
                width = selected.Width;
                height = selected.Height;
            }
        }

        ImGui.Spacing();
        ImGui.TextDisabled("Custom size");

        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var inputWidth = Math.Max(80f * ImGuiHelpers.GlobalScale, (formWidth - spacing) * 0.5f);
        ImGui.SetNextItemWidth(inputWidth);
        if (ImGui.InputInt($"##{idPrefix}Width", ref width, 0, 0))
            selectedPreset = ResolutionPresets.Length - 1;
        DrawTooltip("Width in pixels");

        ImGui.SameLine();
        ImGui.SetNextItemWidth(inputWidth);
        if (ImGui.InputInt($"##{idPrefix}Height", ref height, 0, 0))
            selectedPreset = ResolutionPresets.Length - 1;
        DrawTooltip("Height in pixels");

        width = Math.Clamp(width, ResolutionManagerService.MinimumDimension, ResolutionManagerService.MaximumDimension);
        height = Math.Clamp(height, ResolutionManagerService.MinimumDimension, ResolutionManagerService.MaximumDimension);
    }

    private static float GetFormWidth()
    {
        var available = ImGui.GetContentRegionAvail().X;
        return Math.Min(ResolutionFormWidth * ImGuiHelpers.GlobalScale, available);
    }

    private static void DrawResolutionLoadWarning(ResolutionSize target)
    {
        var pixels = (long)target.Width * target.Height;
        if (target.Width > ResolutionManagerService.MaximumDimension
            || target.Height > ResolutionManagerService.MaximumDimension
            || pixels > ResolutionManagerService.MaximumPixelCount)
        {
            ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f),
                "⚠ This exceeds GPose Cast's 6K safety ceiling and will not be applied.");
            return;
        }

        if (pixels >= 5760L * 3240L)
        {
            ImGui.TextColored(new Vector4(1f, 0.58f, 0.22f, 1f),
                "⚠ 6K is experimental. Heavy ReShade presets may become extremely slow or unstable.");
        }
        else if (pixels >= 5120L * 2880L)
        {
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f),
                "⚠ 5K can cause a large GPU/VRAM load while the shot is rendered.");
        }

    }

    private string[] BuildResolutionPresetLabels()
    {
        var labels = new string[ResolutionPresets.Length];
        for (var i = 0; i < ResolutionPresets.Length; i++)
        {
            var preset = ResolutionPresets[i];
            if (preset.Width <= 0 || preset.Height <= 0)
            {
                labels[i] = preset.Label;
                continue;
            }

            var target = new ResolutionSize(preset.Width, preset.Height);
            labels[i] = manager.GetPreferredPath(target) switch
            {
                ResolutionSessionPath.DisplayMode => $"{preset.Label}   [Display]",
                ResolutionSessionPath.HiResOutput => $"{preset.Label}   [Hi-Res]",
                _ => $"{preset.Label}   [Unavailable]",
            };
        }

        return labels;
    }

    private static int FindResolutionPreset(int width, int height)
    {
        for (var i = 0; i < ResolutionPresets.Length - 1; i++)
        {
            if (ResolutionPresets[i].Width == width && ResolutionPresets[i].Height == height)
                return i;
        }

        return ResolutionPresets.Length - 1;
    }

    private static void DrawStatus(string? message, bool isError, bool busy)
    {
        if (string.IsNullOrWhiteSpace(message) || string.Equals(message, "Ready.", StringComparison.Ordinal))
            return;

        ImGui.Spacing();
        var statusColor = isError
            ? new Vector4(1f, 0.45f, 0.4f, 1f)
            : busy
                ? new Vector4(1f, 0.8f, 0.35f, 1f)
                : new Vector4(0.55f, 0.8f, 1f, 1f);
        ImGui.PushStyleColor(ImGuiCol.Text, statusColor);
        ImGui.TextWrapped(message);
        ImGui.PopStyleColor();
    }

    private static string DisplayModeLabel(FfxivDisplayMode mode) => mode switch
    {
        FfxivDisplayMode.Windowed => "Windowed",
        FfxivDisplayMode.FullScreen => "Full Screen",
        FfxivDisplayMode.Borderless => "Borderless Windowed",
        _ => "Unknown",
    };

    private static void DrawTooltip(string text)
    {
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private readonly record struct ResolutionPreset(int Width, int Height, string Label);
}
