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

        ModifierFlags chordMods = activeModifiers;
        ushort primaryVk = 0;
        string[] parts = normalized.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string part in parts)
        {
            switch (part)
            {
                case "ctrl" or "control":
                    chordMods |= ModifierFlags.Control;
                    break;
                case "shift":
                    chordMods |= ModifierFlags.Shift;
                    break;
                case "alt" or "option" or "opt" or "menu":
                    chordMods |= ModifierFlags.Alt;
                    break;
                case "win" or "windows" or "cmd" or "command" or "super" or "meta":
                    chordMods |= ModifierFlags.Win;
                    break;
                default:
                    if (TryParseKeyCommitVk(part, out ushort vk))
                        primaryVk = vk;
                    break;
            }
        }

        return primaryVk != 0 && RequiresBarrierForVirtualKey(primaryVk, chordMods);
    }

    public static ModifierFlags ExtractHeldModifiers(IReadOnlyList<string>? heldInputs)
    {
        if (heldInputs is null || heldInputs.Count == 0)
            return ModifierFlags.None;

        ModifierFlags flags = ModifierFlags.None;
        foreach (string h in heldInputs)
        {
            switch (h?.Trim().ToLowerInvariant())
            {
                case "ctrl" or "control":
                    flags |= ModifierFlags.Control;
                    break;
                case "shift":
                    flags |= ModifierFlags.Shift;
                    break;
                case "alt" or "option" or "menu":
                    flags |= ModifierFlags.Alt;
                    break;
                case "win" or "windows" or "cmd" or "command" or "super" or "meta":
                    flags |= ModifierFlags.Win;
                    break;
            }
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

        if (literal.IndexOfAny(['\r', '\n']) >= 0)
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
            "enter" or "return" or "ret" or "numpadenter" or "kp_enter" => VkReturn,
            "backspace" or "back" or "bs" => VkBack,
            "delete" or "del" or "forwarddelete" => VkDelete,
            "d" => VkD,
            "s" => VkS,
            _ => 0
        };
        return vk != 0;
    }
}
