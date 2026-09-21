using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GposeCast.Services;

/// <summary>
/// GPose-only hotkey for toggling Resolution Manager's selected Hi-Res target.
/// The binding is intentionally owned by GPose Cast instead of synthesizing keys into FFXIV or ReShade.
/// </summary>
public sealed class ResolutionHotkeyService
{
    private const int VkBack = 0x08;
    private const int VkEscape = 0x1B;
    private const int VkDelete = 0x2E;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;

    private readonly ResolutionManagerService resolutionManager;
    private readonly Configuration configuration;
    private readonly IKeyState keyState;
    private readonly IClientState clientState;
    private HashSet<int> previousPickerKeys = new();
    private bool previousComboDown;

    public bool IsPicking { get; private set; }

    public ResolutionHotkeyService(
        ResolutionManagerService resolutionManager,
        Configuration configuration,
        IKeyState keyState,
        IClientState clientState)
    {
        this.resolutionManager = resolutionManager;
        this.configuration = configuration;
        this.keyState = keyState;
        this.clientState = clientState;
    }

    /// <summary>Human-readable form of the configured toggle binding.</summary>
    public string BindingLabel
    {
        get
        {
            if (configuration.HiResToggleKey <= 0)
                return "Not set";

            var parts = new List<string>(4);
            if (configuration.HiResToggleCtrl) parts.Add("Ctrl");
            if (configuration.HiResToggleShift) parts.Add("Shift");
            if (configuration.HiResToggleAlt) parts.Add("Alt");
            parts.Add(FormatKey(configuration.HiResToggleKey));
            return string.Join(" + ", parts);
        }
    }

    /// <summary>Starts listening for the next keyboard shortcut selected by the user.</summary>
    public void BeginPicking()
    {
        IsPicking = true;
        previousPickerKeys = ReadPressedKeyboardKeys();
        previousComboDown = false;
    }

    public void CancelPicking()
    {
        IsPicking = false;
        previousPickerKeys.Clear();
    }

    public void ClearBinding()
    {
        configuration.HiResToggleKey = 0;
        configuration.HiResToggleCtrl = false;
        configuration.HiResToggleShift = false;
        configuration.HiResToggleAlt = false;
        configuration.Save();
        CancelPicking();
    }

    /// <summary>Polls the configured hotkey and the key picker from Dalamud's framework thread.</summary>
    public void Update()
    {
        if (IsPicking)
        {
            UpdatePicker();
            return;
        }

        if (!clientState.IsGPosing || configuration.HiResToggleKey <= 0)
        {
            previousComboDown = false;
            return;
        }

        var comboDown = IsKeyDown(configuration.HiResToggleKey)
            && (!configuration.HiResToggleCtrl || IsCtrlDown())
            && (!configuration.HiResToggleShift || IsShiftDown())
            && (!configuration.HiResToggleAlt || IsAltDown());

        if (comboDown && !previousComboDown && !IsFfxivTextInputActive())
        {
            var targetWidth = Math.Clamp(configuration.HiResWidth, ResolutionManagerService.MinimumDimension, ResolutionManagerService.MaximumDimension);
            var targetHeight = Math.Clamp(configuration.HiResHeight, ResolutionManagerService.MinimumDimension, ResolutionManagerService.MaximumDimension);

            if (!resolutionManager.IsBusy)
                _ = resolutionManager.RequestToggle(targetWidth, targetHeight, "Hi-Res toggle key");
        }

        previousComboDown = comboDown;
    }

    private void UpdatePicker()
    {
        var current = ReadPressedKeyboardKeys();
        var newlyPressed = current.Except(previousPickerKeys).ToArray();
        previousPickerKeys = current;

        if (newlyPressed.Contains(VkEscape))
        {
            CancelPicking();
            return;
        }

        if (newlyPressed.Contains(VkBack) || newlyPressed.Contains(VkDelete))
        {
            ClearBinding();
            return;
        }

        var mainKey = newlyPressed.FirstOrDefault(code => !IsModifierCode(code));
        if (mainKey <= 0)
            return;

        configuration.HiResToggleKey = mainKey;
        configuration.HiResToggleCtrl = IsCtrlDown();
        configuration.HiResToggleShift = IsShiftDown();
        configuration.HiResToggleAlt = IsAltDown();
        configuration.Save();
        CancelPicking();

        // The key used to finish the picker is still physically held on this framework tick.
        // Treat the newly configured combo as already down so assigning a shortcut never also
        // toggles Hi-Res immediately; the user must release it and press it again.
        previousComboDown = true;
    }

    private HashSet<int> ReadPressedKeyboardKeys()
    {
        var keys = new HashSet<int>();
        foreach (var key in Enum.GetValues<VirtualKey>())
        {
            var code = (int)key;
            if (code <= 0 || code <= 0x06) // Skip mouse buttons and NO_KEY-like values.
                continue;

            if (IsKeyDown(code))
                keys.Add(code);
        }

        return keys;
    }

    private bool IsKeyDown(int code)
    {
        try
        {
            return keyState[(VirtualKey)code];
        }
        catch
        {
            return false;
        }
    }

    private bool IsCtrlDown() => IsKeyDown(VkControl) || IsKeyDown(VkLControl) || IsKeyDown(VkRControl);
    private bool IsShiftDown() => IsKeyDown(VkShift) || IsKeyDown(VkLShift) || IsKeyDown(VkRShift);
    private bool IsAltDown() => IsKeyDown(VkMenu) || IsKeyDown(VkLMenu) || IsKeyDown(VkRMenu);

    private static bool IsModifierCode(int code) => code is
        VkShift or VkControl or VkMenu or VkLShift or VkRShift or VkLControl or VkRControl or VkLMenu or VkRMenu;

    private static string FormatKey(int code)
    {
        if (code is >= 0x30 and <= 0x39 || code is >= 0x41 and <= 0x5A)
            return ((char)code).ToString();

        if (code is >= 0x70 and <= 0x87)
            return $"F{code - 0x6F}";

        return ((VirtualKey)code).ToString();
    }

    private static unsafe bool IsFfxivTextInputActive()
    {
        try
        {
            var uiModule = UIModule.Instance();
            if (uiModule == null)
                return false;

            var raptureAtkModule = uiModule->GetRaptureAtkModule();
            return raptureAtkModule != null && raptureAtkModule->AtkModule.IsTextInputActive();
        }
        catch
        {
            // A text-input guard should never make the hotkey subsystem fatal after an FFXIV update.
            return false;
        }
    }
}
