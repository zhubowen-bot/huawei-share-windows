using LumiShare.ShellExt;

namespace LumiShare.Tests;

public class SendCommandLineTests
{
    [Theory]
    [InlineData("file.txt", "file.txt")]
    [InlineData(@"C:\dir\file.txt", @"C:\dir\file.txt")]
    [InlineData("", "\"\"")]
    [InlineData("hello world.txt", "\"hello world.txt\"")]
    [InlineData(@"C:\my dir\", "\"C:\\my dir\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a\\ b", "\"a\\ b\"")]
    public void Quote_FollowsCommandLineRules(string arg, string expected)
    {
        Assert.Equal(expected, SendCommandLine.Quote(arg));
    }

    [Fact]
    public void BuildArguments_JoinsSendSwitchAndQuotedPaths()
    {
        var args = SendCommandLine.BuildArguments(new[] { @"C:\a b.txt", @"C:\c.txt" });

        Assert.Equal("--send \"C:\\a b.txt\" C:\\c.txt", args);
    }

    [Fact]
    public void BuildArguments_SkipsEmptyPaths()
    {
        var args = SendCommandLine.BuildArguments(new[] { "", null!, @"C:\c.txt" });

        Assert.Equal("--send C:\\c.txt", args);
    }

    [Fact]
    public void BuildArguments_NoPaths_IsJustTheSwitch()
    {
        Assert.Equal("--send", SendCommandLine.BuildArguments(Array.Empty<string>()));
        Assert.Equal("--send", SendCommandLine.BuildArguments(null!));
    }
}
