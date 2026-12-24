using System.Globalization;
using System.Numerics;
using System.Text;

namespace RecursiveAI.OneWasm.Text;

/// <summary>Number literals (specification section "Values" of the text format). Each method returns false for a
/// literal that is malformed or out of range.</summary>
internal static class Numbers
{
    /// <summary>An unsigned integer up to <paramref name="max"/>.</summary>
    public static bool TryUnsigned(ReadOnlySpan<char> text, ulong max, out ulong value)
    {
        value = 0;
        bool hex = text.StartsWith("0x");
        if (hex)
        {
            text = text[2..];
        }

        if (!IsDigits(text, hex))
        {
            return false;
        }

        ulong radix = hex ? 16UL : 10UL;
        foreach (char c in text)
        {
            if (c == '_')
            {
                continue;
            }

            ulong digit = (ulong)Lexer.Hex(c);
            if (digit > max || value > (max - digit) / radix)
            {
                return false;
            }

            value = (value * radix) + digit;
        }

        return true;
    }

    /// <summary>An integer of <paramref name="bits"/> bits, written signed or unsigned, as its bit pattern.</summary>
    public static bool TryInteger(ReadOnlySpan<char> text, int bits, out ulong value)
    {
        bool negative = text.StartsWith("-");
        if (negative || text.StartsWith("+"))
        {
            text = text[1..];
            ulong max = (1UL << (bits - 1)) - (negative ? 0UL : 1UL);
            if (!TryUnsigned(text, max, out value))
            {
                return false;
            }

            if (negative)
            {
                value = (0 - value) & (ulong.MaxValue >> (64 - bits));
            }

            return true;
        }

        return TryUnsigned(text, ulong.MaxValue >> (64 - bits), out value);
    }

    /// <summary>The bits of an <c>f32</c> (<paramref name="bits"/> 32) or <c>f64</c> (64) literal.</summary>
    public static bool TryFloat(ReadOnlySpan<char> text, int bits, out ulong value)
    {
        int fractionBits = bits == 32 ? 23 : 52;
        ulong sign = 0;
        if (text.StartsWith("-") || text.StartsWith("+"))
        {
            sign = text[0] == '-' ? 1UL << (bits - 1) : 0;
            text = text[1..];
        }

        ulong infinity = ((1UL << (bits - 1 - fractionBits)) - 1) << fractionBits;
        value = 0;
        if (text is "inf")
        {
            value = sign | infinity;
            return true;
        }

        if (text is "nan")
        {
            value = sign | infinity | (1UL << (fractionBits - 1));
            return true;
        }

        if (text.StartsWith("nan:0x"))
        {
            if (!TryUnsigned(text[4..], (1UL << fractionBits) - 1, out ulong payload) || payload == 0)
            {
                return false;
            }

            value = sign | infinity | payload;
            return true;
        }

        bool hex = text.StartsWith("0x");
        if (hex)
        {
            text = text[2..];
        }

        // digits ('.' digits?)? ((e|p) sign? digits)?
        int exponentAt = hex ? text.IndexOfAny('p', 'P') : text.IndexOfAny('e', 'E');
        ReadOnlySpan<char> mantissa = exponentAt < 0 ? text : text[..exponentAt];
        ReadOnlySpan<char> exponent = exponentAt < 0 ? default : text[(exponentAt + 1)..];
        int point = mantissa.IndexOf('.');
        ReadOnlySpan<char> whole = point < 0 ? mantissa : mantissa[..point];
        ReadOnlySpan<char> fraction = point < 0 ? default : mantissa[(point + 1)..];
        bool negativeExponent = exponent.StartsWith("-");
        ReadOnlySpan<char> exponentDigits = negativeExponent || exponent.StartsWith("+") ? exponent[1..] : exponent;
        if (!IsDigits(whole, hex) || (!fraction.IsEmpty && !IsDigits(fraction, hex))
            || (exponentAt >= 0 && !IsDigits(exponentDigits, hex: false)))
        {
            return false;
        }

        if (hex)
        {
            long power = 0;
            foreach (char c in exponentDigits)
            {
                if (c != '_')
                {
                    power = Math.Min((power * 10) + (c - '0'), 1L << 40);
                }
            }

            if (!TryHexFloat(whole, fraction, negativeExponent ? -power : power, bits, out value))
            {
                return false;
            }
        }
        else
        {
            var plain = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (c != '_')
                {
                    plain.Append(c);
                }
            }

            // .NET rounds decimal text to the nearest value, straight to the target width.
            string digits = plain.ToString();
            value = bits == 32
                ? BitConverter.SingleToUInt32Bits(float.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture))
                : BitConverter.DoubleToUInt64Bits(double.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture));
            if (value == infinity)
            {
                return false;
            }
        }

        value |= sign;
        return true;
    }

    // Digits with single underscores between them.
    private static bool IsDigits(ReadOnlySpan<char> text, bool hex)
    {
        bool afterDigit = false;
        foreach (char c in text)
        {
            if (hex ? char.IsAsciiHexDigit(c) : char.IsAsciiDigit(c))
            {
                afterDigit = true;
            }
            else if (c == '_' && afterDigit)
            {
                afterDigit = false;
            }
            else
            {
                return false;
            }
        }

        return afterDigit;
    }

    // Rounds mantissa * 2^exponent to the nearest value, ties to even.
    private static bool TryHexFloat(
        ReadOnlySpan<char> whole, ReadOnlySpan<char> fraction, long exponent, int bits, out ulong value)
    {
        ulong mantissa = 0;
        bool sticky = false;
        foreach (char c in whole)
        {
            if (c == '_')
            {
                continue;
            }

            if (mantissa >> 60 == 0)
            {
                mantissa = (mantissa << 4) | (uint)Lexer.Hex(c);
            }
            else
            {
                sticky |= c != '0';
                exponent += 4;
            }
        }

        foreach (char c in fraction)
        {
            if (c == '_')
            {
                continue;
            }

            if (mantissa >> 60 == 0)
            {
                mantissa = (mantissa << 4) | (uint)Lexer.Hex(c);
                exponent -= 4;
            }
            else
            {
                sticky |= c != '0';
            }
        }

        value = 0;
        if (mantissa == 0)
        {
            return true;
        }

        int fractionBits = bits == 32 ? 23 : 52;
        int bias = bits == 32 ? 127 : 1023;
        long top = exponent + BitOperations.Log2(mantissa);
        if (top > bias)
        {
            return false;
        }

        // The exponent of the result's lowest bit; subnormals share the smallest one.
        long lowest = Math.Max(top, 1 - bias) - fractionBits;
        long shift = lowest - exponent;
        ulong rounded;
        if (shift <= 0)
        {
            rounded = mantissa << (int)-shift;
        }
        else if (shift > 64)
        {
            rounded = 0;
        }
        else
        {
            ulong half = 1UL << (int)(shift - 1);
            ulong rest = mantissa & (half | (half - 1));
            rounded = shift == 64 ? 0 : mantissa >> (int)shift;
            if (rest > half || (rest == half && (sticky || (rounded & 1) != 0)))
            {
                rounded++;
            }
        }

        // Adding the significand, leading bit included, lets a round-up carry into the exponent.
        value = rounded + ((ulong)(lowest + fractionBits + bias - 1) << fractionBits);
        return value < (ulong)((2 * bias) + 1) << fractionBits;
    }
}
