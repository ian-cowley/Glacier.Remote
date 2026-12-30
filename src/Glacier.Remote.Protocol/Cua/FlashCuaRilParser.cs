namespace Glacier.Remote.Protocol.Cua;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Strict zero-regex parser and formatter for FlashCUA RIL actions matching <c>GrammarPresets.FlashCuaRilCfg</c>.
/// Supported verbs: click, double_click, right_click, move, drag, type, key, hotkey, scroll, wait, done.
/// </summary>
public static class FlashCuaRilParser
{
    public const char OpenDelimiter = '«';
    public const char CloseDelimiter = '»';

    public static bool TryParse(string? input, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "FlashCUA action input is empty.";
            return false;
        }

        ReadOnlySpan<char> span = input.AsSpan().Trim();
        if (span.Length < 3 || span[0] != OpenDelimiter || span[^1] != CloseDelimiter)
        {
            error = "FlashCUA action must be wrapped in '«...»' delimiters.";
            return false;
        }

        ReadOnlySpan<char> body = span[1..^1];
        if (body.SequenceEqual("done"))
        {
            action = new FlashCuaRilAction(FlashCuaActionKind.Done);
            return true;
        }

        int bang = body.IndexOf('!');
        if (bang <= 0 || bang == body.Length - 1)
        {
            error = $"Invalid FlashCUA action body '{body.ToString()}'.";
            return false;
        }

        ReadOnlySpan<char> verb = body[..bang];
        ReadOnlySpan<char> args = body[(bang + 1)..];

        switch (verb)
        {
            case "click":
                return TryParsePoint(FlashCuaActionKind.Click, args, out action, out error);
            case "double_click":
                return TryParsePoint(FlashCuaActionKind.DoubleClick, args, out action, out error);
            case "right_click":
                return TryParsePoint(FlashCuaActionKind.RightClick, args, out action, out error);
            case "move":
                return TryParsePoint(FlashCuaActionKind.Move, args, out action, out error);
            case "drag":
                return TryParseDrag(args, out action, out error);
            case "type":
                return TryParseType(args, out action, out error);
            case "key":
                return TryParseKey(args, out action, out error);
            case "hotkey":
                return TryParseHotkey(args, out action, out error);
            case "scroll":
                return TryParseScroll(args, out action, out error);
            case "wait":
                return TryParseWait(args, out action, out error);
            default:
                error = $"Unknown FlashCUA action verb '{verb.ToString()}'.";
                return false;
        }
    }

    public static FlashCuaRilAction Parse(string input)
    {
        if (!TryParse(input, out FlashCuaRilAction? action, out string? error) || action is null)
            throw new FormatException(error ?? "Invalid FlashCUA action.");
        return action;
    }

    public static string Format(FlashCuaRilAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Kind switch
        {
            FlashCuaActionKind.Click => $"«click!{action.X},{action.Y}»",
            FlashCuaActionKind.DoubleClick => $"«double_click!{action.X},{action.Y}»",
            FlashCuaActionKind.RightClick => $"«right_click!{action.X},{action.Y}»",
            FlashCuaActionKind.Move => $"«move!{action.X},{action.Y}»",
            FlashCuaActionKind.Drag => $"«drag!{action.X},{action.Y},{action.X2},{action.Y2}»",
            FlashCuaActionKind.Type => $"«type!{action.Text ?? string.Empty}»",
            FlashCuaActionKind.Key => $"«key!{action.Text ?? string.Empty}»",
            FlashCuaActionKind.Hotkey => $"«hotkey!{string.Join(',', action.Keys ?? [])}»",
            FlashCuaActionKind.Scroll => $"«scroll!{action.ScrollDirection.ToString().ToLowerInvariant()},{action.Amount}»",
            FlashCuaActionKind.Wait => $"«wait!{action.Amount}»",
            FlashCuaActionKind.Done => "«done»",
            _ => throw new ArgumentOutOfRangeException(nameof(action), action.Kind, "Unsupported FlashCUA action kind.")
        };
    }

    private static bool TryParsePoint(FlashCuaActionKind kind, ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        int comma = args.IndexOf(',');
        if (comma <= 0 || comma == args.Length - 1 || args[(comma + 1)..].IndexOf(',') >= 0)
        {
            error = $"{kind} requires exactly 'x,y' coordinates.";
            return false;
        }

        if (!TryParseBoundedInt(args[..comma], 1, 4, out int x) ||
            !TryParseBoundedInt(args[(comma + 1)..], 1, 4, out int y))
        {
            error = $"{kind} coordinates must be 1..4 digit unsigned integers.";
            return false;
        }

        action = new FlashCuaRilAction(kind, X: x, Y: y);
        error = null;
        return true;
    }

    private static bool TryParseDrag(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        Span<int> coords = stackalloc int[4];
        ReadOnlySpan<char> rem = args;
        for (int i = 0; i < 4; i++)
        {
            int comma = rem.IndexOf(',');
            ReadOnlySpan<char> part;
            if (i < 3)
            {
                if (comma <= 0 || comma == rem.Length - 1)
                {
                    error = "drag requires exactly 'x1,y1,x2,y2' coordinates.";
                    return false;
                }
                part = rem[..comma];
                rem = rem[(comma + 1)..];
            }
            else
            {
                if (comma >= 0)
                {
                    error = "drag requires exactly 4 coordinates.";
                    return false;
                }
                part = rem;
            }

            if (!TryParseBoundedInt(part, 1, 4, out coords[i]))
            {
                error = "drag coordinates must be 1..4 digit unsigned integers.";
                return false;
            }
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Drag, X: coords[0], Y: coords[1], X2: coords[2], Y2: coords[3]);
        error = null;
        return true;
    }

    private static bool TryParseType(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        if (args.IsEmpty)
        {
            error = "type text must not be empty.";
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            char c = args[i];
            if (c is OpenDelimiter or CloseDelimiter || c < 0x20)
            {
                error = "type text contains disallowed delimiter or control character.";
                return false;
            }
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Type, Text: args.ToString());
        error = null;
        return true;
    }

    private static bool TryParseKey(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        if (!IsValidKeyToken(args))
        {
            error = $"Invalid key token '{args.ToString()}'.";
            return false;
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Key, Text: args.ToString());
        error = null;
        return true;
    }

    private static bool TryParseHotkey(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        var keys = new List<string>(4);
        ReadOnlySpan<char> rem = args;
        while (true)
        {
            int comma = rem.IndexOf(',');
            ReadOnlySpan<char> part = comma >= 0 ? rem[..comma] : rem;
            if (!IsValidKeyToken(part))
            {
                error = $"Invalid hotkey token '{part.ToString()}'.";
                return false;
            }
            keys.Add(part.ToString());
            if (comma < 0) break;
            rem = rem[(comma + 1)..];
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Hotkey, Keys: keys.ToArray());
        error = null;
        return true;
    }

    private static bool TryParseScroll(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        int comma = args.IndexOf(',');
        if (comma <= 0 || comma == args.Length - 1 || args[(comma + 1)..].IndexOf(',') >= 0)
        {
            error = "scroll requires 'direction,amount'.";
            return false;
        }

        ReadOnlySpan<char> dirSpan = args[..comma];
        FlashCuaScrollDirection dir;
        if (dirSpan.SequenceEqual("up")) dir = FlashCuaScrollDirection.Up;
        else if (dirSpan.SequenceEqual("down")) dir = FlashCuaScrollDirection.Down;
        else if (dirSpan.SequenceEqual("left")) dir = FlashCuaScrollDirection.Left;
        else if (dirSpan.SequenceEqual("right")) dir = FlashCuaScrollDirection.Right;
        else
        {
            error = $"Invalid scroll direction '{dirSpan.ToString()}'.";
            return false;
        }

        if (!TryParseBoundedInt(args[(comma + 1)..], 1, 4, out int amount))
        {
            error = "scroll amount must be a 1..4 digit unsigned integer.";
            return false;
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Scroll, ScrollDirection: dir, Amount: amount);
        error = null;
        return true;
    }

    private static bool TryParseWait(ReadOnlySpan<char> args, out FlashCuaRilAction? action, out string? error)
    {
        action = null;
        if (!TryParseBoundedInt(args, 1, 5, out int ms))
        {
            error = "wait duration must be a 1..5 digit unsigned integer (ms).";
            return false;
        }

        action = new FlashCuaRilAction(FlashCuaActionKind.Wait, Amount: ms);
        error = null;
        return true;
    }

    private static bool TryParseBoundedInt(ReadOnlySpan<char> span, int minDigits, int maxDigits, out int value)
    {
        value = 0;
        if (span.Length < minDigits || span.Length > maxDigits)
            return false;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] is < '0' or > '9')
                return false;
        }
        return int.TryParse(span, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidKeyToken(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            bool ok = (c is >= 'A' and <= 'Z') ||
                      (c is >= 'a' and <= 'z') ||
                      (c is >= '0' and <= '9') ||
                      c is '_' or '+' or '-';
            if (!ok)
                return false;
        }
        return true;
    }
}
