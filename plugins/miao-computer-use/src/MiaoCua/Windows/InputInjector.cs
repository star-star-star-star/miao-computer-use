using System.Runtime.InteropServices;
using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public sealed record InputResult(
    double ActionMs,
    string Method,
    int EventCount,
    double? ActivationMs = null,
    string? Detail = null);

public sealed class InputInjector
{
    private static readonly Dictionary<string, KeySpec> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Return"] = new(0x0D, false, false),
        ["Enter"] = new(0x0D, false, false),
        ["Tab"] = new(0x09, false, false),
        ["Escape"] = new(0x1B, false, false),
        ["Esc"] = new(0x1B, false, false),
        ["BackSpace"] = new(0x08, false, false),
        ["Backspace"] = new(0x08, false, false),
        ["Delete"] = new(0x2E, true, false),
        ["Del"] = new(0x2E, true, false),
        ["Insert"] = new(0x2D, true, false),
        ["Ins"] = new(0x2D, true, false),
        ["Space"] = new(0x20, false, false),
        ["Left"] = new(0x25, true, false),
        ["Up"] = new(0x26, true, false),
        ["Right"] = new(0x27, true, false),
        ["Down"] = new(0x28, true, false),
        ["Home"] = new(0x24, true, false),
        ["End"] = new(0x23, true, false),
        ["PageUp"] = new(0x21, true, false),
        ["Prior"] = new(0x21, true, false),
        ["PageDown"] = new(0x22, true, false),
        ["Next"] = new(0x22, true, false),
        ["PrintScreen"] = new(0x2C, true, false),
        ["Print"] = new(0x2C, true, false),
        ["Pause"] = new(0x13, false, false),
        ["CapsLock"] = new(0x14, false, false),
        ["NumLock"] = new(0x90, true, false),
        ["ScrollLock"] = new(0x91, false, false),
        ["Control_L"] = new(0xA2, false, true),
        ["Control_R"] = new(0xA3, true, true),
        ["Ctrl_L"] = new(0xA2, false, true),
        ["Ctrl_R"] = new(0xA3, true, true),
        ["Control"] = new(0xA2, false, true),
        ["Ctrl"] = new(0xA2, false, true),
        ["Shift_L"] = new(0xA0, false, true),
        ["Shift_R"] = new(0xA1, false, true),
        ["Shift"] = new(0xA0, false, true),
        ["Alt_L"] = new(0xA4, false, true),
        ["Alt_R"] = new(0xA5, true, true),
        ["Alt"] = new(0xA4, false, true),
    };

    private static readonly Dictionary<string, char> CharacterAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["period"] = '.',
        ["comma"] = ',',
        ["slash"] = '/',
        ["backslash"] = '\\',
        ["semicolon"] = ';',
        ["apostrophe"] = '\'',
        ["grave"] = '`',
        ["minus"] = '-',
        ["equal"] = '=',
        ["plus"] = '+',
        ["bracketleft"] = '[',
        ["bracketright"] = ']',
        ["less"] = '<',
        ["greater"] = '>',
        ["question"] = '?',
        ["colon"] = ':',
        ["exclam"] = '!',
        ["at"] = '@',
        ["numbersign"] = '#',
        ["dollar"] = '$',
        ["percent"] = '%',
        ["asciicircum"] = '^',
        ["ampersand"] = '&',
        ["asterisk"] = '*',
        ["parenleft"] = '(',
        ["parenright"] = ')',
        ["underscore"] = '_',
        ["braceleft"] = '{',
        ["braceright"] = '}',
        ["bar"] = '|',
        ["asciitilde"] = '~',
        ["quotedbl"] = '"',
    };

    private static readonly HashSet<string> BlockedWindowsKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Meta", "Meta_L", "Meta_R", "Win", "Win_L", "Win_R", "Windows", "Super", "OS", "Cmd", "Command",
    };

    private readonly WindowManager _windows;

    public InputInjector(WindowManager windows)
    {
        _windows = windows;
    }

    public InputResult Click(IntPtr hwnd, int screenX, int screenY, string button, int clickCount)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        EnsurePointOnTarget(hwnd, screenX, screenY);

        var (down, up) = ButtonFlags(button);
        var inputs = new List<NativeMethods.INPUT>
        {
            MouseInput(screenX, screenY, NativeMethods.MOUSEEVENTF_MOVE |
                NativeMethods.MOUSEEVENTF_ABSOLUTE |
                NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
        };
        for (var index = 0; index < Math.Clamp(clickCount, 1, 3); index++)
        {
            inputs.Add(MouseInput(screenX, screenY, down, 0));
            inputs.Add(MouseInput(screenX, screenY, up, 0));
        }

        Send(inputs);
        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_mouse",
            inputs.Count,
            activation);
    }

    public InputResult MovePointer(IntPtr hwnd, int screenX, int screenY)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        EnsurePointOnTarget(hwnd, screenX, screenY);
        Send(new[]
        {
            MouseInput(
                screenX,
                screenY,
                NativeMethods.MOUSEEVENTF_MOVE |
                NativeMethods.MOUSEEVENTF_ABSOLUTE |
                NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                0),
        });
        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_mouse_move",
            1,
            activation);
    }

    public InputResult PressKey(IntPtr hwnd, string chord)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        var tokens = ParseChord(chord);
        var inputs = new List<NativeMethods.INPUT>(tokens.Count * 2);
        foreach (var token in tokens)
        {
            inputs.Add(KeyboardInput(token.Vk, token.Extended, keyUp: false));
        }

        for (var index = tokens.Count - 1; index >= 0; index--)
        {
            var token = tokens[index];
            inputs.Add(KeyboardInput(token.Vk, token.Extended, keyUp: true));
        }

        Send(inputs);
        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_keyboard",
            inputs.Count,
            activation,
            $"keys={tokens.Count}");
    }

    public InputResult TypeText(IntPtr hwnd, string text, int chunkSize = 128)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        if (text.Length == 0)
        {
            return new InputResult(0, "sendinput_unicode", 0, activation);
        }

        var effectiveChunkSize = Math.Clamp(chunkSize, 1, 512);
        var totalEvents = 0;
        for (var offset = 0; offset < text.Length; offset += effectiveChunkSize)
        {
            var count = Math.Min(effectiveChunkSize, text.Length - offset);
            var inputs = new NativeMethods.INPUT[count * 2];
            for (var index = 0; index < count; index++)
            {
                var character = text[offset + index];
                inputs[index * 2] = UnicodeInput(character, keyUp: false);
                inputs[index * 2 + 1] = UnicodeInput(character, keyUp: true);
            }

            Send(inputs);
            totalEvents += inputs.Length;
        }

        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_unicode",
            totalEvents,
            activation,
            $"characters={text.Length}");
    }

    public InputResult Scroll(IntPtr hwnd, int screenX, int screenY, int scrollX, int scrollY)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        EnsurePointOnTarget(hwnd, screenX, screenY);
        if (scrollX == 0 && scrollY == 0)
        {
            throw new McpToolException("scroll_x and scroll_y cannot both be zero.", "invalid_scroll");
        }

        var inputs = new List<NativeMethods.INPUT>
        {
            MouseInput(screenX, screenY, NativeMethods.MOUSEEVENTF_MOVE |
                NativeMethods.MOUSEEVENTF_ABSOLUTE |
                NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
        };
        if (scrollX != 0)
        {
            inputs.Add(MouseInput(screenX, screenY, NativeMethods.MOUSEEVENTF_HWHEEL, scrollX));
        }

        if (scrollY != 0)
        {
            // Match the sky API: positive scroll_y scrolls down, negative scrolls up.
            inputs.Add(MouseInput(screenX, screenY, NativeMethods.MOUSEEVENTF_WHEEL, -scrollY));
        }

        Send(inputs);
        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_wheel",
            inputs.Count,
            activation);
    }

    public InputResult Drag(
        IntPtr hwnd,
        int fromX,
        int fromY,
        int toX,
        int toY,
        string button,
        int durationMs)
    {
        var start = RuntimeClock.NowMs;
        var activation = EnsureForeground(hwnd);
        EnsurePointOnTarget(hwnd, fromX, fromY);
        var (down, up) = ButtonFlags(button);

        if (durationMs <= 0)
        {
            var inputs = new List<NativeMethods.INPUT>
            {
                MouseInput(fromX, fromY, NativeMethods.MOUSEEVENTF_MOVE |
                    NativeMethods.MOUSEEVENTF_ABSOLUTE |
                    NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
                MouseInput(fromX, fromY, down, 0),
                MouseInput(toX, toY, NativeMethods.MOUSEEVENTF_MOVE |
                    NativeMethods.MOUSEEVENTF_ABSOLUTE |
                    NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
                MouseInput(toX, toY, up, 0),
            };
            Send(inputs);
            return new InputResult(
                Math.Round(RuntimeClock.ElapsedMs(start), 3),
                "sendinput_drag",
                inputs.Count,
                activation,
                "steps=1");
        }

        var steps = Math.Clamp(durationMs / 10, 2, 24);
        var initial = new NativeMethods.INPUT[]
        {
            MouseInput(fromX, fromY, NativeMethods.MOUSEEVENTF_MOVE |
                NativeMethods.MOUSEEVENTF_ABSOLUTE |
                NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
            MouseInput(fromX, fromY, down, 0),
        };
        Send(initial);
        var delay = Math.Max(1, durationMs / steps);
        var eventCount = initial.Length;
        for (var step = 1; step <= steps; step++)
        {
            if (step > 1)
            {
                Thread.Sleep(delay);
            }

            var x = fromX + (int)Math.Round((toX - fromX) * (step / (double)steps));
            var y = fromY + (int)Math.Round((toY - fromY) * (step / (double)steps));
            Send(new[]
            {
                MouseInput(x, y, NativeMethods.MOUSEEVENTF_MOVE |
                    NativeMethods.MOUSEEVENTF_ABSOLUTE |
                    NativeMethods.MOUSEEVENTF_VIRTUALDESK, 0),
            });
            eventCount++;
        }

        Send(new[] { MouseInput(toX, toY, up, 0) });
        eventCount++;
        return new InputResult(
            Math.Round(RuntimeClock.ElapsedMs(start), 3),
            "sendinput_drag",
            eventCount,
            activation,
            $"steps={steps}");
    }

    private double EnsureForeground(IntPtr hwnd)
    {
        var activation = _windows.ActivateWindow(hwnd);
        if (!activation.Success)
        {
            throw new McpToolException(
                activation.Error ?? "Could not activate the target window.",
                "activation_failed");
        }

        return activation.ElapsedMs;
    }

    private static void EnsurePointOnTarget(IntPtr hwnd, int screenX, int screenY)
    {
        if (!WindowManager.IsPointOnTarget(hwnd, screenX, screenY, out var pointHwnd))
        {
            throw new McpToolException(
                $"Point ({screenX}, {screenY}) is covered by another window (hwnd=0x{pointHwnd.ToInt64():X}). " +
                "Call activate_window or refresh the window state before acting.",
                "point_obscured");
        }
    }

    private static List<KeySpec> ParseChord(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord))
        {
            throw new McpToolException("Key chord cannot be empty.", "invalid_key");
        }

        var parts = chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw new McpToolException($"Invalid key chord '{chord}'.", "invalid_key");
        }

        var modifiers = new List<KeySpec>();
        var mainKeys = new List<KeySpec>();
        void AddModifier(KeySpec modifier)
        {
            if (!modifiers.Any(existing => existing.Vk == modifier.Vk))
            {
                modifiers.Add(modifier);
            }
        }

        foreach (var part in parts)
        {
            if (BlockedWindowsKeys.Contains(part))
            {
                throw new McpToolException(
                    "Windows/Meta key shortcuts are disabled in this prototype.",
                    "windows_key_disabled");
            }

            var spec = ResolveKey(part);
            if (spec.IsModifier)
            {
                AddModifier(spec);
            }
            else
            {
                foreach (var requiredModifier in spec.RequiredModifiers)
                {
                    AddModifier(requiredModifier);
                }

                mainKeys.Add(spec);
            }
        }

        if (mainKeys.Count == 0)
        {
            throw new McpToolException($"Key chord '{chord}' contains modifiers but no key.", "invalid_key");
        }

        var sequence = new List<KeySpec>(modifiers.Count + mainKeys.Count);
        sequence.AddRange(modifiers);
        sequence.AddRange(mainKeys);
        return sequence;
    }

    private static KeySpec ResolveKey(string token)
    {
        if (NamedKeys.TryGetValue(token, out var named))
        {
            return named;
        }

        if (token.Length >= 2 && (token[0] == 'F' || token[0] == 'f') &&
            int.TryParse(token.AsSpan(1), out var functionIndex) &&
            functionIndex is >= 1 and <= 24)
        {
            return new KeySpec((ushort)(0x70 + functionIndex - 1), false, false);
        }

        if (token.Length == 1)
        {
            return ResolveCharacter(token[0]);
        }

        if (CharacterAliases.TryGetValue(token, out var alias))
        {
            return ResolveCharacter(alias);
        }

        throw new McpToolException($"Unknown key token '{token}'.", "invalid_key");
    }

    private static KeySpec ResolveCharacter(char character)
    {
        if (character is >= 'a' and <= 'z')
        {
            return new KeySpec((ushort)char.ToUpperInvariant(character), false, false);
        }

        if (character is >= 'A' and <= 'Z' or >= '0' and <= '9')
        {
            return new KeySpec(character, false, false);
        }

        var scan = NativeMethods.VkKeyScanW(character);
        if (scan == -1)
        {
            throw new McpToolException($"Character '{character}' has no virtual key mapping.", "invalid_key");
        }

        var vk = (ushort)(scan & 0xFF);
        var shiftState = (scan >> 8) & 0xFF;
        var required = new List<KeySpec>();
        if ((shiftState & 0x01) != 0)
        {
            required.Add(new KeySpec(0xA0, false, true));
        }

        if ((shiftState & 0x02) != 0)
        {
            required.Add(new KeySpec(0xA2, false, true));
        }

        if ((shiftState & 0x04) != 0)
        {
            required.Add(new KeySpec(0xA4, false, true));
        }

        var extended = vk is 0x25 or 0x26 or 0x27 or 0x28 or 0x21 or 0x22 or 0x23 or 0x24 or 0x2D or 0x2E;
        return new KeySpec(vk, extended, false, required);
    }

    private static NativeMethods.INPUT KeyboardInput(ushort vk, bool extended, bool keyUp)
    {
        var scanCode = (ushort)NativeMethods.MapVirtualKeyW(vk, 0);
        var flags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0u;
        if (scanCode != 0)
        {
            flags |= NativeMethods.KEYEVENTF_SCANCODE;
            if (extended)
            {
                flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
            }
        }

        return new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            Union = new NativeMethods.InputUnion
            {
                Keyboard = new NativeMethods.KEYBDINPUT
                {
                    VirtualKey = scanCode == 0 ? vk : (ushort)0,
                    ScanCode = scanCode,
                    Flags = flags,
                },
            },
        };
    }

    private static NativeMethods.INPUT UnicodeInput(char character, bool keyUp)
    {
        return new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            Union = new NativeMethods.InputUnion
            {
                Keyboard = new NativeMethods.KEYBDINPUT
                {
                    VirtualKey = 0,
                    ScanCode = character,
                    Flags = NativeMethods.KEYEVENTF_UNICODE |
                        (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0),
                },
            },
        };
    }

    private static NativeMethods.INPUT MouseInput(int screenX, int screenY, uint flags, int mouseData)
    {
        var (absoluteX, absoluteY) = ToAbsoluteCoordinates(screenX, screenY);
        return new NativeMethods.INPUT
        {
            Type = NativeMethods.INPUT_MOUSE,
            Union = new NativeMethods.InputUnion
            {
                Mouse = new NativeMethods.MOUSEINPUT
                {
                    Dx = absoluteX,
                    Dy = absoluteY,
                    MouseData = unchecked((uint)mouseData),
                    Flags = flags,
                },
            },
        };
    }

    private static (int X, int Y) ToAbsoluteCoordinates(int screenX, int screenY)
    {
        var virtualLeft = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        var virtualTop = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        var virtualWidth = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN));
        var virtualHeight = Math.Max(1, NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));
        var clampedX = Math.Clamp(screenX, virtualLeft, virtualLeft + virtualWidth - 1);
        var clampedY = Math.Clamp(screenY, virtualTop, virtualTop + virtualHeight - 1);
        var absoluteX = (int)Math.Round((clampedX - virtualLeft) * 65535.0 / Math.Max(1, virtualWidth - 1));
        var absoluteY = (int)Math.Round((clampedY - virtualTop) * 65535.0 / Math.Max(1, virtualHeight - 1));
        return (absoluteX, absoluteY);
    }

    private static (uint Down, uint Up) ButtonFlags(string button) =>
        (button ?? "left").Trim().ToLowerInvariant() switch
        {
            "left" or "l" => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP),
            "right" or "r" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" or "m" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP),
            _ => throw new McpToolException($"Unsupported mouse button '{button}'.", "invalid_button"),
        };

    private static void Send(IReadOnlyList<NativeMethods.INPUT> inputs)
    {
        if (inputs.Count == 0)
        {
            return;
        }

        var array = inputs as NativeMethods.INPUT[] ?? inputs.ToArray();
        var inputSize = Marshal.SizeOf<NativeMethods.INPUT>();
        var sent = NativeMethods.SendInput((uint)array.Length, array, inputSize);
        if (sent != array.Length)
        {
            var error = Marshal.GetLastWin32Error();
            throw new McpToolException(
                $"SendInput injected {sent}/{array.Length} events (Win32 error {error}).",
                "sendinput_failed");
        }
    }

    private sealed record KeySpec(
        ushort Vk,
        bool Extended,
        bool IsModifier,
        IReadOnlyList<KeySpec>? Required = null)
    {
        public IReadOnlyList<KeySpec> RequiredModifiers => Required ?? Array.Empty<KeySpec>();
    }
}
