using Ro3Emu.Loc;

namespace Ro3Emu.Setup.Tests;

/// <summary>
/// Ro3Loc's text and SID fallback on the invented map embedded in this test assembly: exact, segment and template
/// entries, bracket punctuation, unknown text, Thai/English preservation, SID recovery and repeated mapping.
/// </summary>
public class Ro3LocTests
{
    const string ThaiConfirm = "ยืนยัน"; // ยืนยัน

    [Fact]
    public void SyntheticMapTranslatesChineseAndLeavesThaiAndEnglishAlone()
    {
        Assert.Equal("Alpha", Ro3Loc.Map("测试甲"));
        Assert.Equal("【Boss】Alpha", Ro3Loc.Map("【首领】测试甲"));
        Assert.Equal("Lv.7", Ro3Loc.Map("等级7"));
        Assert.Equal("Alpha is ready", Ro3Loc.Map("测试甲 is ready"));
        Assert.Equal(ThaiConfirm, Ro3Loc.Map(ThaiConfirm));
        Assert.Equal("Confirm", Ro3Loc.Map("Confirm"));
    }

    [Fact]
    public void CjkPunctuationAloneNeedsNoTranslationAndUnknownChineseIsKept()
    {
        Assert.Equal("、", Ro3Loc.Map("、"));
        Assert.Equal("；", Ro3Loc.Map("；"));
        Assert.Equal("【Boss】Alpha", Ro3Loc.Map("【Boss】Alpha"));
        Assert.Equal("未知文本", Ro3Loc.Map("未知文本"));
        Assert.Equal("【未知】", Ro3Loc.Map("【未知】"));
    }

    [Fact]
    public void MappingTwiceIsSafeAndIdempotent()
    {
        Assert.Equal("Alpha", Ro3Loc.Map(Ro3Loc.Map("测试甲")));
        Assert.Equal("【Boss】Alpha", Ro3Loc.Map(Ro3Loc.Map("【首领】测试甲")));
        Assert.Equal(ThaiConfirm, Ro3Loc.Map(Ro3Loc.Map(ThaiConfirm)));
        Assert.Equal("未知文本", Ro3Loc.Map(Ro3Loc.Map("未知文本")));
    }

    [Fact]
    public void SidMapsChineseFallbacksAndLeavesThaiAndEnglishAlone()
    {
        Assert.Equal("Alpha", Ro3Loc.Sid("测试甲", 12345));
        Assert.Equal("【Boss】Alpha", Ro3Loc.Sid("【首领】测试甲", 12345));
        Assert.Equal(ThaiConfirm, Ro3Loc.Sid(ThaiConfirm, 12345));
        Assert.Equal("Confirm", Ro3Loc.Sid("Confirm", 12345));
        Assert.Equal("未知文本", Ro3Loc.Sid("未知文本", 12345));
        Assert.Equal("测试甲测试乙", Ro3Loc.Sid("测试甲测试乙", 12345)); // only an exact row is replaced
    }

    [Fact]
    public void ColorStyledCategoryTagIsMappedWhileColorAndThaiTitleStay()
    {
        const string title = "เริ่มการทดสอบถัดไป";
        const string styled = $"<color=#ec8c2f>[示例标签]</color>  {title}";
        const string mapped = $"<color=#ec8c2f>[Sample Tag]</color>  {title}";
        Assert.Equal(mapped, Ro3Loc.Map(styled));
        Assert.Equal(mapped, Ro3Loc.Map(Ro3Loc.Map(styled)));
        Assert.Equal($"<color=#90643e>[Sample Tag]</color>{title}", Ro3Loc.Map($"<color=#90643e>[示例标签]</color>{title}"));
        Assert.Equal(styled, Ro3Loc.Sid(styled, 13150300005)); // not a whole map key: the text sink maps it when drawn
        Assert.Equal("^{1}[Sample Tag]^{2}", Ro3Loc.Map("^{1}[示例标签]^{2}"));
        // Official Thai/English tags and unknown Chinese categories are left untouched.
        Assert.Equal($"<color=#ec8c2f>[Conquer]</color>  {title}", Ro3Loc.Map($"<color=#ec8c2f>[Conquer]</color>  {title}"));
        Assert.Equal($"<color=#ec8c2f>[未知类别]</color>  {title}", Ro3Loc.Map($"<color=#ec8c2f>[未知类别]</color>  {title}"));
    }

    [Fact]
    public void SidRecoversMissingValuesFromTheSidFixture()
    {
        Assert.Equal("Beta", Ro3Loc.Sid("", 900001));
        Assert.Equal("Beta", Ro3Loc.Sid("None", 900001));
        Assert.Equal("Beta", Ro3Loc.Sid("Not Find Key>>>>>>>>900001", 900001));
        Assert.Equal("", Ro3Loc.Sid("", 900002)); // no fixture row: keep the client's value
        Assert.Equal("None", Ro3Loc.Sid("None", 900002));
    }
}
