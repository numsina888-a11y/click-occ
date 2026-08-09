using System.Text.RegularExpressions;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Text;

/// <summary>
/// 敏感信息正则扫描。只产出脱敏样本（138****1234），完整串绝不写入日志或 guide.json。
/// </summary>
public static partial class SensitivePatternScanner
{
    [GeneratedRegex(@"(?<!\d)1[3-9]\d{9}(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(
        @"(?<![0-9Xx])[1-9]\d{5}(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])\d{3}[\dXx](?![0-9Xx])",
        RegexOptions.CultureInvariant)]
    private static partial Regex IdCardRegex();

    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){15,18}\d(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex BankCardRegex();

    [GeneratedRegex(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex EmailRegex();

    /// <summary>扫描一段文本，返回风险提示。rect 为该文本对应的图像坐标区域（可为 Empty）。</summary>
    public static List<RiskHint> Scan(string? text, RectI rect, PrivacySettings? settings = null)
    {
        var hints = new List<RiskHint>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return hints;
        }

        var s = settings ?? new PrivacySettings();
        if (!s.EnableRegexRiskScan)
        {
            return hints;
        }

        if (s.ScanIdCard)
        {
            AddMatches(hints, IdCardRegex(), text!, RiskKind.IdCard, rect);
        }

        if (s.ScanPhone)
        {
            AddMatches(hints, PhoneRegex(), text!, RiskKind.Phone, rect);
        }

        if (s.ScanBankCard)
        {
            foreach (Match m in BankCardRegex().Matches(text!))
            {
                string digits = KeepDigits(m.Value);
                if (digits.Length is < 16 or > 19)
                {
                    continue;
                }

                if (!PassesLuhn(digits))
                {
                    continue;
                }

                // 身份证会被银行卡正则误命中，已由 Luhn + 长度双重过滤；再排一次重
                if (hints.Exists(h => h.Kind == RiskKind.IdCard))
                {
                    continue;
                }

                hints.Add(new RiskHint
                {
                    Kind = RiskKind.BankCard,
                    Sample = Mask(digits),
                    Rect = rect,
                });
            }
        }

        if (s.ScanEmail)
        {
            AddMatches(hints, EmailRegex(), text!, RiskKind.Email, rect);
        }

        return hints;
    }

    private static void AddMatches(
        List<RiskHint> hints, Regex regex, string text, RiskKind kind, RectI rect)
    {
        foreach (Match m in regex.Matches(text))
        {
            hints.Add(new RiskHint
            {
                Kind = kind,
                Sample = kind == RiskKind.Email ? MaskEmail(m.Value) : Mask(m.Value),
                Rect = rect,
            });
        }
    }

    /// <summary>脱敏：保留前 3 后 4，中间星号。短串保留前 1 后 1。</summary>
    public static string Mask(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Length <= 4)
        {
            return new string('*', value.Length);
        }

        if (value.Length <= 8)
        {
            return value[..1] + new string('*', value.Length - 2) + value[^1..];
        }

        return value[..3] + new string('*', Math.Max(4, value.Length - 7)) + value[^4..];
    }

    public static string MaskEmail(string email)
    {
        int at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0)
        {
            return Mask(email);
        }

        string local = email[..at];
        string domain = email[at..];
        string maskedLocal = local.Length <= 2
            ? new string('*', local.Length)
            : local[..1] + new string('*', local.Length - 2) + local[^1..];
        return maskedLocal + domain;
    }

    private static string KeepDigits(string s)
    {
        Span<char> buf = s.Length <= 64 ? stackalloc char[s.Length] : new char[s.Length];
        int n = 0;
        foreach (char c in s)
        {
            if (char.IsAsciiDigit(c))
            {
                buf[n++] = c;
            }
        }

        return new string(buf[..n]);
    }

    /// <summary>Luhn 校验，用于把"一长串数字"和真实银行卡号区分开，显著降低误报。</summary>
    public static bool PassesLuhn(string digits)
    {
        if (string.IsNullOrEmpty(digits))
        {
            return false;
        }

        int sum = 0;
        bool alternate = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            if (!char.IsAsciiDigit(digits[i]))
            {
                return false;
            }

            int d = digits[i] - '0';
            if (alternate)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            alternate = !alternate;
        }

        return sum % 10 == 0;
    }
}
