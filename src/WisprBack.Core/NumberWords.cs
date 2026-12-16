using System.Text;

namespace WisprBack.Core;

/// <summary>English number words. The Hindi voice garbles long digit strings, so Hindi text gets these instead.</summary>
public static class NumberWords
{
    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
    ];

    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];

    public static string Integer(long n)
    {
        if (n < 0) return "minus " + Integer(-n);
        if (n < 20) return Ones[n];
        if (n < 100) return Tens[n / 10] + (n % 10 > 0 ? " " + Ones[n % 10] : "");
        if (n < 1000) return Ones[n / 100] + " hundred" + (n % 100 > 0 ? " " + Integer(n % 100) : "");

        var sb = new StringBuilder();
        foreach (var (size, name) in new[] { (1_000_000_000_000L, "trillion"), (1_000_000_000L, "billion"), (1_000_000L, "million"), (1_000L, "thousand") })
        {
            if (n < size) continue;
            sb.Append(Integer(n / size)).Append(' ').Append(name);
            n %= size;
            if (n > 0) sb.Append(' ');
        }
        if (n > 0) sb.Append(Integer(n));
        return sb.ToString();
    }

    /// <summary>"9.3" → "nine point three"; "007" → "zero zero seven"; long digit runs are read digit by digit.</summary>
    public static string Number(string digits)
    {
        var dot = digits.IndexOf('.');
        var whole = dot < 0 ? digits : digits[..dot];
        var sb = new StringBuilder();
        if (whole.Length == 0) sb.Append("zero");
        else if (whole.Length > 12 || (whole.Length > 1 && whole[0] == '0')) sb.Append(DigitByDigit(whole));
        else sb.Append(Integer(long.Parse(whole)));
        if (dot >= 0 && dot < digits.Length - 1) sb.Append(" point ").Append(DigitByDigit(digits[(dot + 1)..]));
        return sb.ToString();
    }

    /// <summary>"23:40" → "twenty three forty"; "9:05" → "nine oh five"; "10:00" → "ten o'clock".</summary>
    public static string Time(int h, int m) =>
        m == 0 ? Integer(h) + " o'clock" : Integer(h) + " " + (m < 10 ? "oh " + Ones[m] : Integer(m));

    private static string DigitByDigit(string s) => string.Join(' ', s.Where(char.IsAsciiDigit).Select(c => Ones[c - '0']));
}
