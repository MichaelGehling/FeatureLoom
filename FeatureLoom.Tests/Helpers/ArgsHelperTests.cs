using FeatureLoom.Helpers;
using Xunit;
using System.Collections.Generic;
using System.Linq;

namespace FeatureLoom.Helpers;

public class ArgsHelperTests
{
    [Fact]
    public void Parses_Named_And_Valueless_Arguments()
    {
        var args = new[] { "-name=Teddy", "-friends", "Jim", "Carl" };
        var helper = new ArgsHelper(args);

        Assert.Equal("Teddy", helper.GetFirstByKey("name"));
        Assert.True(helper.HasKey("friends"));
        var friends = helper.GetAllAfterKey("friends").ToArray();
        Assert.Equal(new[] { "Jim", "Carl" }, friends);
    }

    [Fact]
    public void Parses_Named_And_Valueless_Arguments_CaseInsensitive()
    {
        var args = new[] { "-Name=Teddy", "-FRIENDS", "Jim", "Carl" };
        var helper = new ArgsHelper(args);

        Assert.Equal("Teddy", helper.GetFirstByKey("NAME"));
        Assert.True(helper.HasKey("friends"));
        var friends = helper.GetAllAfterKey("FrIeNdS").ToArray();
        Assert.Equal(new[] { "Jim", "Carl" }, friends);
    }

    [Fact]
    public void Parses_Arguments_From_String_With_Quotes()
    {
        var helper = new ArgsHelper("-name=\"Teddy Bear\" -desc='A \"quoted\" value' plainValue");

        Assert.Equal("Teddy Bear", helper.GetFirstByKey("name"));
        Assert.Equal("A \"quoted\" value", helper.GetFirstByKey("desc"));
        Assert.Equal("plainValue", helper.GetByIndex(2));
    }

    [Fact]
    public void Parses_Arguments_From_String_With_Quotes_CaseInsensitive()
    {
        var helper = new ArgsHelper("-NAME=\"Teddy Bear\" -DESC='A \"quoted\" value' plainValue");

        Assert.Equal("Teddy Bear", helper.GetFirstByKey("name"));
        Assert.Equal("A \"quoted\" value", helper.GetFirstByKey("DESC"));
        Assert.Equal("plainValue", helper.GetByIndex(2));
    }

    [Fact]
    public void Returns_Null_For_Missing_Key()
    {
        var helper = new ArgsHelper(new[] { "-foo=bar" });
        Assert.Null(helper.GetFirstByKey("missing"));
    }

    [Fact]
    public void Returns_Null_For_Missing_Key_CaseInsensitive()
    {
        var helper = new ArgsHelper(new[] { "-FOO=bar" });
        Assert.Null(helper.GetFirstByKey("missing"));
    }

    [Fact]
    public void Can_Get_By_Index_And_Convert_Type()
    {
        var helper = new ArgsHelper(new[] { "-NUM=42", "true" });
        Assert.True(helper.TryGetByIndex<int>(0, out var num));
        Assert.Equal(42, num);
        Assert.True(helper.TryGetByIndex<bool>(1, out var flag));
        Assert.True(flag);
    }

    [Fact]
    public void Can_Get_All_By_Key()
    {
        var helper = new ArgsHelper(new[] { "-tag=one", "-tag=two", "-tag=three" });
        var tags = helper.GetAllByKey("tag").ToArray();
        Assert.Equal(new[] { "one", "two", "three" }, tags);
    }

    [Fact]
    public void Can_Get_All_By_Key_CaseInsensitive()
    {
        var helper = new ArgsHelper(new[] { "-TAG=one", "-tag=two", "-Tag=three" });
        var tags = helper.GetAllByKey("tAg").ToArray();
        Assert.Equal(new[] { "one", "two", "three" }, tags);
    }

    [Fact]
    public void Can_Find_Index_By_Key()
    {
        var helper = new ArgsHelper(new[] { "-a=1", "-b=2", "-c=3" });
        Assert.Equal(1, helper.FindIndexByKey("b"));
        Assert.Equal(-1, helper.FindIndexByKey("x"));
    }

    [Fact]
    public void Can_Find_Index_By_Key_CaseInsensitive()
    {
        var helper = new ArgsHelper(new[] { "-A=1", "-B=2", "-C=3" });
        Assert.Equal(1, helper.FindIndexByKey("b"));
        Assert.Equal(-1, helper.FindIndexByKey("x"));
    }

    [Fact]
    public void SplitArgs_ClosingQuote_DoesNotEndTheArgument()
    {
        var helper = new ArgsHelper("-path=\"C:\\My Files\"\\sub \"a b\"c next");
        Assert.Equal("C:\\My Files\\sub", helper.GetFirstByKey("path"));
        Assert.Equal(new[] { "a bc", "next" }, helper.GetAllByKey("").ToArray());
    }

    [Fact]
    public void SplitArgs_HandlesEscapedQuotesEmptyQuotesAndWhitespace()
    {
        var helper = new ArgsHelper("  \"say \\\"hi\\\"\"   ''  'it\\'s'  ");
        Assert.Equal(new[] { "say \"hi\"", "", "it's" }, helper.GetAllByKey("").ToArray());

        Assert.Equal(0, new ArgsHelper("   ").Count);
        Assert.Equal(0, new ArgsHelper((string)null).Count);
    }

    [Fact]
    public void GetAllAfterKey_ReturnsKeyValueAndFollowingPositionalValues()
    {
        var helper = new ArgsHelper("-name=Teddy -friends Jim Carl -other=x Tom -FRIENDS=Ann Bob");
        Assert.Equal(new[] { "Jim", "Carl", "Ann", "Bob" }, helper.GetAllAfterKey("friends").ToArray());
        Assert.Equal(new[] { "x", "Tom" }, helper.GetAllAfterKey("other").ToArray());
        Assert.Empty(helper.GetAllAfterKey("missing"));
    }

    [Fact]
    public void KeyLookups_SupportStartIndexNullKeyAndConversion()
    {
        var helper = new ArgsHelper(new[] { "-n=1", "positional", "-n=2", "-flag" });

        Assert.Equal(2, helper.FindIndexByKey("N", 1));
        Assert.Equal(-1, helper.FindIndexByKey("n", 3));
        Assert.Equal(1, helper.FindIndexByKey(null));
        Assert.True(helper.HasKey("FLAG"));
        Assert.False(helper.HasKey("none"));
        Assert.Equal("", helper.GetFirstByKey("flag"));

        Assert.True(helper.TryGetFirstByKey("n", out int n));
        Assert.Equal(1, n);
        Assert.False(helper.TryGetFirstByKey("flag", out int _));
        Assert.False(helper.TryGetFirstByKey("none", out int _));
    }

    [Fact]
    public void IndexAccess_OutOfRangeOrNotConvertible_ReturnsDefault()
    {
        var helper = new ArgsHelper(new[] { "abc" });
        Assert.Null(helper.GetByIndex(1));
        Assert.Null(helper.GetByIndex(-1));
        Assert.False(helper.TryGetByIndex(0, out int number));
        Assert.Equal(0, number);
    }

    [Fact]
    public void CustomBulletAndAssignment_AddAndEnumeration()
    {
        var helper = new ArgsHelper(new[] { "/Mode:fast", "-notakey", "/verbose" }, '/', ':');
        helper.Add("Extra", "value");
        helper.Add(null, "nokey");

        Assert.Equal(5, helper.Count);
        Assert.Equal(new[]
        {
            new KeyValuePair<string, string>("mode", "fast"),
            new KeyValuePair<string, string>("", "-notakey"),
            new KeyValuePair<string, string>("verbose", ""),
            new KeyValuePair<string, string>("extra", "value"),
            new KeyValuePair<string, string>("", "nokey"),
        }, helper.ToArray());

        int count = 0;
        foreach (object _ in (System.Collections.IEnumerable)helper) count++;
        Assert.Equal(5, count);
    }
}