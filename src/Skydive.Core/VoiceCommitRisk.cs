namespace Skydive.Core;

/// <summary>
/// Native Windows commit-risk classifier determining which desktop actions must wait at the voice
/// commit barrier while a spoken correction is being resolved (aligned with macOS PR #120 + Windows semantics).
/// Key-up, mouse-up, and <see cref="ReleaseAction"/> are NEVER gated.
/// </summary>
public static class VoiceCommitRisk
{
    public const ushort VkBack = 0x08;
    public const ushort VkReturn = 0x0D;
    public const ushort VkDelete = 0x2E;
    public const ushort VkD = 0x44;
    public const ushort VkS = 0x53;

    [Flags]
    public enum ModifierFlags
    {
        None = 0,
        Control = 1 << 0,
        Shift = 1 << 1,
        Alt = 1 << 2,
        Win = 1 << 3
    }

    public static bool RequiresBarrierForMouseButton(string? button)
    {
        if (string.IsNullOrWhiteSpace(button))
            return true; // Default ClickAction button is "left" (primary)
        return button.Trim().ToLowerInvariant() is "left" or "primary" or "lmb";
    }

    public static bool RequiresBarrierForVirtualKey(ushort virtualKey, ModifierFlags modifiers)
    {
        switch (virtualKey)
        {
            case VkReturn:
            case VkBack:
            case VkDelete:
                return true;
            case VkS:
                // Alt+S: Send in Outlook / Windows mail clients
                return modifiers == ModifierFlags.Alt;
            case VkD:
                // Ctrl+Shift+D / Win+Shift+D: Send shortcut parity
                return (modifiers & ModifierFlags.Shift) != 0 &&
                       ((modifiers & ModifierFlags.Control) != 0 || (modifiers & ModifierFlags.Win) != 0);
            default:
                return false;
        }
    }

    public static bool RequiresBarrierForKeyToken(string? token, ModifierFlags activeModifiers = ModifierFlags.None)
    {
        if (string.IsNullOrWhiteSpace(token))
            return false;

        string normalized = token.Trim().ToLowerInvariant();
        if (!normalized.Contains('+', StringComparison.Ordinal))
        {
            return TryParseKeyCommitVk(normalized, out ushort singleVk) &&
                   RequiresBarrierForVirtualKey(singleVk, activeModifiers);
        }

        // PR #120 Round-2 P1: Evaluate BOTH cumulative press-order prefixes (e.g. `alt+s+shift` hits Alt+S
        // before Shift is pressed!) AND final combined modifiers so no trailing modifier can mask an unsafe prefix!
        ModifierFlags prefixMods = activeModifiers;
        ModifierFlags allMods = activeModifiers;
        var chordVks = new List<ushort>(4);
        string[] parts = normalized.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            if (TryParseModifierToken(part, out ModifierFlags mod))
            {
                prefixMods |= mod;
                allMods |= mod;
            }
            else if (TryParseKeyCommitVk(part, out ushort vk))
            {
                if (RequiresBarrierForVirtualKey(vk, prefixMods))
                    return true;
                chordVks.Add(vk);
            }
        }

        foreach (ushort vk in chordVks)
        {
            if (RequiresBarrierForVirtualKey(vk, allMods))
                return true;
        }
        return false;
    }

    public static bool TryParseModifierToken(string? rawToken, out ModifierFlags flag)
    {
        flag = ModifierFlags.None;
        if (string.IsNullOrWhiteSpace(rawToken))
            return false;
        switch (rawToken.Trim().ToLowerInvariant())
        {
            case "ctrl" or "control" or "lctrl" or "rctrl" or "leftctrl" or "rightctrl" or "leftcontrol" or "rightcontrol" or "lcontrol" or "rcontrol":
                flag = ModifierFlags.Control;
                return true;
            case "shift" or "lshift" or "rshift" or "leftshift" or "rightshift":
                flag = ModifierFlags.Shift;
                return true;
            case "alt" or "option" or "opt" or "menu" or "lalt" or "ralt" or "roption" or "leftalt" or "rightalt" or "lmenu" or "rmenu" or "lopt" or "ropt":
                flag = ModifierFlags.Alt;
                return true;
            case "win" or "windows" or "cmd" or "command" or "super" or "meta" or "lwin" or "rwin" or "leftwin" or "rightwin" or "lcmd" or "rcmd":
                flag = ModifierFlags.Win;
                return true;
            default:
                return false;
        }
    }

    public static ModifierFlags ModifierFlagFromVirtualKey(ushort vk) => vk switch
    {
        0x11 or 0xA2 or 0xA3 => ModifierFlags.Control,
        0x10 or 0xA0 or 0xA1 => ModifierFlags.Shift,
        0x12 or 0xA4 or 0xA5 => ModifierFlags.Alt,
        0x5B or 0x5C => ModifierFlags.Win,
        _ => ModifierFlags.None
    };

    public static bool RequiresBarrierForVirtualKeys(IReadOnlyList<ushort> virtualKeys, ModifierFlags activeModifiers)
    {
        // PR #120 Round-2 P1: Check cumulative press-order prefixes AND final combined modifiers!
        ModifierFlags prefix = activeModifiers;
        ModifierFlags combined = activeModifiers;
        foreach (ushort vk in virtualKeys)
        {
            ModifierFlags mod = ModifierFlagFromVirtualKey(vk);
            prefix |= mod;
            combined |= mod;
            if (mod == ModifierFlags.None && RequiresBarrierForVirtualKey(vk, prefix))
                return true;
        }
        foreach (ushort vk in virtualKeys)
        {
            if (RequiresBarrierForVirtualKey(vk, combined))
                return true;
        }
        return false;
    }

    public static ModifierFlags ExtractHeldModifiers(IReadOnlyList<string>? heldInputs)
    {
        if (heldInputs is null || heldInputs.Count == 0)
            return ModifierFlags.None;

        ModifierFlags flags = ModifierFlags.None;
        foreach (string h in heldInputs)
        {
            if (TryParseModifierToken(h, out ModifierFlags mod))
                flags |= mod;
        }
        return flags;
    }

    public static bool RequiresBarrier(
        WireAction? action,
        IReadOnlyList<string>? heldInputs = null,
        string? activeAppName = null)
    {
        if (action is null)
            return false;

        ModifierFlags activeMods = ExtractHeldModifiers(heldInputs);
        return action switch
        {
            ClickAction click => RequiresBarrierForMouseButton(click.Button),
            HoldAction hold => VirtualCursorSessionController.IsMouseHoldTarget(hold.Target)
                ? RequiresBarrierForMouseButton(hold.Target)
                : RequiresBarrierForKeyToken(hold.Target, activeMods),
            PressKeysAction press => RequiresBarrierForKeyToken(press.Key, activeMods),
            HotkeyAction hotkey => RequiresBarrierForKeyToken(hotkey.Chord, activeMods),
            TextAction text => TextContainsCommitTrigger(text.Literal, activeAppName),
            ReleaseAction => false,
            _ => false
        };
    }

    public static bool TextContainsCommitTrigger(string? literal, string? activeAppName = null)
    {
        if (string.IsNullOrEmpty(literal))
            return false;

        if (literal.IndexOfAny(['\r', '\n', '\t']) >= 0)
            return true;

        // Windows 11 UWP Calculator maps '=' directly to VK_RETURN in DesktopActions.TryTypeCalculatorKeys!
        if (!string.IsNullOrWhiteSpace(activeAppName) &&
            (activeAppName.Equals("CalculatorApp", StringComparison.OrdinalIgnoreCase) ||
             activeAppName.Equals("Calculator", StringComparison.OrdinalIgnoreCase)) &&
            literal.Contains('=', StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool TryParseKeyCommitVk(string normalizedToken, out ushort vk)
    {
        vk = normalizedToken switch
        {
            "enter" or "return" or "ret" or "numpadenter" or "kp_enter" or "keypad_enter" => VkReturn,
            "backspace" or "back" or "bs" => VkBack,
            "delete" or "del" or "forwarddelete" => VkDelete,
            "d" => VkD,
            "s" => VkS,
            _ => 0
        };
        return vk != 0;
    }
}
