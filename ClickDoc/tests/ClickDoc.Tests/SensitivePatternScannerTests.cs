using ClickDoc.Core.Models;
using ClickDoc.Core.Text;

namespace ClickDoc.Tests;

public class SensitivePatternScannerTests
{
    [Fact]
    public void Scan_PhoneNumber_ProducesMaskedPhoneHint()
    {
        var hints = SensitivePatternScanner.Scan("手机：13812345678", RectI.Empty, new PrivacySettings());

        hints.Should().ContainSingle();
        hints[0].Kind.Should().Be(RiskKind.Phone);
        hints[0].Sample.Should().Be("138****5678");
    }

    [Fact]
    public void Scan_IdCard_IsDetectedButNotAsBankCard()
    {
        const string id = "11010519491231002X";
        var hints = SensitivePatternScanner.Scan($"身份证：{id}", RectI.Empty, new PrivacySettings());

        hints.Should().Contain(h => h.Kind == RiskKind.IdCard);
        hints.Should().NotContain(h => h.Kind == RiskKind.BankCard);
        hints.Should().NotContain(h => h.Kind == RiskKind.Email);
    }

    [Fact]
    public void Scan_LuhnValidCardNumber_ProducesBankCardHint()
    {
        const string card = "4111111111111111"; // Visa 测试卡号，Luhn 合法
        var hints = SensitivePatternScanner.Scan($"卡号：{card}", RectI.Empty, new PrivacySettings());

        hints.Should().ContainSingle();
        hints[0].Kind.Should().Be(RiskKind.BankCard);
        hints[0].Sample.Should().Be("411*********1111");
    }

    [Fact]
    public void Scan_Email_ProducesMaskedEmailHint()
    {
        var hints = SensitivePatternScanner.Scan("邮箱 a.b@c.com", RectI.Empty, new PrivacySettings());

        hints.Should().ContainSingle();
        hints[0].Kind.Should().Be(RiskKind.Email);
        hints[0].Sample.Should().Be("a*b@c.com");
    }

    [Fact]
    public void Scan_DisabledRegexScan_ReturnsEmpty()
    {
        var settings = new PrivacySettings { EnableRegexRiskScan = false };
        var hints = SensitivePatternScanner.Scan("手机：13812345678", RectI.Empty, settings);

        hints.Should().BeEmpty();
    }

    [Fact]
    public void Scan_NullOrEmptyText_ReturnsEmpty()
    {
        SensitivePatternScanner.Scan(null, RectI.Empty).Should().BeEmpty();
        SensitivePatternScanner.Scan("   ", RectI.Empty).Should().BeEmpty();
    }

    [Theory]
    [InlineData("13812345678", "138****5678")]
    [InlineData("ab", "**")]
    [InlineData("abcd", "****")]
    [InlineData("abcdefgh", "a******h")]
    [InlineData("", "")]
    public void Mask_VariousLengths(string input, string expected)
    {
        SensitivePatternScanner.Mask(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("x@y.com", "*@y.com")]
    [InlineData("ab@c.com", "**@c.com")]
    [InlineData("toolong@x.io", "t*****g@x.io")]
    public void MaskEmail_PreservesDomain(string input, string expected)
    {
        SensitivePatternScanner.MaskEmail(input).Should().Be(expected);
    }

    [Theory]
    [InlineData("4111111111111111", true)]
    [InlineData("4111111111111112", false)]
    [InlineData("", false)]
    [InlineData("1234567890123456", false)]
    public void PassesLuhn_KnownValues(string digits, bool expected)
    {
        SensitivePatternScanner.PassesLuhn(digits).Should().Be(expected);
    }
}
