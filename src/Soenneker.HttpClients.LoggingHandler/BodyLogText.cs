using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Soenneker.HttpClients.LoggingHandler;

internal static class BodyLogText
{
    // C0 and C1 control characters, including DEL. Preserve tabs and line breaks.
    private static readonly SearchValues<char> _controls = SearchValues.Create(
        "\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000b\u000c\u000e\u000f\u0010\u0011\u0012" +
        "\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001a\u001b\u001c\u001d\u001e\u001f\u007f\u0080\u0081" +
        "\u0082\u0083\u0084\u0085\u0086\u0087\u0088\u0089\u008a\u008b\u008c\u008d\u008e\u008f\u0090\u0091\u0092\u0093\u0094\u0095\u0096\u0097\u0098\u0099\u009a\u009b\u009c\u009d\u009e\u009f");

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static string EscapeControls(string text)
    {
        ReadOnlySpan<char> source = text;
        int first = source.IndexOfAnyExceptInRange(' ', '~');
        if (first >= 0 && !NeedsEscape(source[first]))
        {
            ReadOnlySpan<char> remaining = source[first..];
            int low = remaining.IndexOfAnyInRange('\0', '\u001f');
            int high = remaining.IndexOfAnyInRange('\u007f', '\u009f');
            int control = low < 0 ? high : high < 0 ? low : Math.Min(low, high);
            if (control >= 0 && !NeedsEscape(remaining[control]))
                control = remaining.IndexOfAny(_controls);
            first = control < 0 ? -1 : first + control;
        }

        if (first < 0)
            return text;

        int end = source.LastIndexOfAny(_controls) + 1;
        int size = text.Length;
        ReadOnlySpan<char> escaped = source[first..end];
        while (escaped.Length >= 16 && Vector256.IsHardwareAccelerated)
        {
            uint controls = ControlMask(escaped);
            size = checked(size + 5 * BitOperations.PopCount(controls));
            escaped = escaped[16..];
        }

        foreach (char c in escaped)
        {
            if (NeedsEscape(c))
                size = checked(size + 5);
        }

        return string.Create(size, (text, first, end), static (output, state) =>
        {
            state.text.AsSpan(0, state.first).CopyTo(output);
            int index = state.first;
            const string hex = "0123456789abcdef";
            ReadOnlySpan<char> remaining = state.text.AsSpan(state.first, state.end - state.first);
            // Copy long runs in bulk only when the extra output per input character is small.
            bool sparse = output.Length - state.text.Length < remaining.Length / 4;
            while (!remaining.IsEmpty)
            {
                char c = remaining[0];
                if (!NeedsEscape(c))
                {
                    int count = 1;
                    if (sparse && remaining.Length >= 16 && Vector256.IsHardwareAccelerated)
                    {
                        count = PlainLength(remaining);
                        remaining[..count].CopyTo(output[index..]);
                        index += count;
                    }
                    else
                        output[index++] = c;
                    remaining = remaining[count..];
                    continue;
                }

                remaining = remaining[1..];
                output[index++] = '\\';
                output[index++] = 'u';
                output[index++] = '0';
                output[index++] = '0';
                output[index++] = hex[c >> 4];
                output[index++] = hex[c & 15];
            }

            state.text.AsSpan(state.end).CopyTo(output[index..]);
        });
    }

    private static bool NeedsEscape(char value) => char.IsControl(value) && value is not ('\r' or '\n' or '\t');

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ControlMask(ReadOnlySpan<char> text)
    {
        Vector256<ushort> block = Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(MemoryMarshal.Cast<char, ushort>(text)));
        // Unsigned subtraction maps DEL and the C1 range to 0..32.
        Vector256<ushort> controls = Vector256.LessThan(block, Vector256.Create((ushort)32)) |
            Vector256.LessThan(block - Vector256.Create((ushort)127), Vector256.Create((ushort)33));
        Vector256<ushort> spaces = Vector256.Equals(block, Vector256.Create((ushort)'\r')) |
            Vector256.LessThan(block - Vector256.Create((ushort)'\t'), Vector256.Create((ushort)2));
        return (controls & ~spaces).ExtractMostSignificantBits();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int PlainLength(ReadOnlySpan<char> source)
    {
        int offset = 0;
        while (source.Length - offset >= 16)
        {
            uint mask = ControlMask(source[offset..]);
            if (mask != 0)
                return offset + BitOperations.TrailingZeroCount(mask);
            offset += 16;
        }

        return offset;
    }
}
