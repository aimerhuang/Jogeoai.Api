using System.Diagnostics;
using System.Text;

namespace Jogeoai.Tests;

/// <summary>两组用例共用的部分：docker 的替身和它记下的内容。</summary>
public abstract class FreeCheckDeleteShell : IDisposable
{
    protected const string Code = "abcdef12";
    protected static readonly string Token = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
    protected static readonly string Repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    protected readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("free-check-delete-");

    public void Dispose() => folder.Delete(recursive: true);

    protected const string Listing = $"| 没有删除任何数据 | 确认码：{Code}。核对无误后…… |";
    protected static readonly string Script = Path.Combine(Repository, "scripts/free-check-delete.sh");

    protected string[] Calls => folder.GetFiles("call-*").OrderBy(file => file.Name, StringComparer.Ordinal).Select(file => File.ReadAllText(file.FullName)).ToArray();

    /// <summary>某处的命令被执行了：各用例夹带的命令都是建一个名为 ran 的文件。</summary>
    protected bool Ran => File.Exists(Path.Combine(folder.FullName, "ran")) || File.Exists(Path.Combine(Repository, "ran"));

    /// <param name="program">要启动的程序。</param>
    /// <param name="arguments">参数。</param>
    /// <param name="reply">docker 的替身每次返回的内容。</param>
    /// <param name="first">第一次（查询清单）用几秒。</param>
    /// <param name="second">第二次（删除）用几秒；做完留下一个名为 deleted 的文件。</param>
    protected ProcessStartInfo Start(string program, IEnumerable<string> arguments, string reply, int first = 0, int second = 0)
    {
        File.WriteAllText(Path.Combine(folder.FullName, "reply"), reply);
        var docker = Path.Combine(folder.FullName, "docker");
        File.WriteAllText(docker, $"#!/bin/sh\nn=$(ls \"$STUB\" | grep -c call)\ncat > \"$STUB/call-$n\"\nif [ \"$n\" = 0 ]; then sleep {first}; else sleep {second}; touch \"$STUB/deleted\"; fi\ncat \"$STUB/reply\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder.FullName };
        start.Environment["PATH"] = $"{folder.FullName}:{Environment.GetEnvironmentVariable("PATH")}";
        start.Environment["STUB"] = folder.FullName;
        return start;
    }
}

/// <summary>
/// scripts/free-check-delete.sh：把访客发来的内容当数据读，只取其中的令牌。docker 是替身，只记下收到的内容，不连数据库，每次都返回同一份带确认码的清单。
/// 这里从管道输入；粘贴多行和 Ctrl-C 只有在真正的终端里才有区别，见 <see cref="FreeCheckDeleteTerminalTests"/>。
/// </summary>
public sealed class FreeCheckDeleteShellTests : FreeCheckDeleteShell
{
    private async Task<(int Exit, string Output, string[] Calls)> RunAsync(string input, string reply = Listing, params string[] arguments)
    {
        using var process = Process.Start(Start("bash", [Script, .. arguments], reply))!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output, Calls);
    }

    // The link comes from a stranger. Whatever is written behind the token never reaches a shell or the database.
    [Theory]
    [InlineData("?from=mail$(touch ran)")]
    [InlineData("?from=`touch ran`")]
    [InlineData("';DROP TABLE free_checks;#")]
    [InlineData("\" ; touch ran ; \"")]
    [InlineData("\\' OR 1=1 -- ")]
    public async Task OnlyTheTokenOfTheLinkIsUsed(string tail)
    {
        var (exit, _, calls) = await RunAsync($"请删除 https://site.example.test/check/{Token}{tail}\n{Code}\n");
        Assert.Equal(0, exit);
        Assert.False(Ran);
        var script = await File.ReadAllTextAsync(Path.Combine(Repository, "scripts/free-check-delete.sql"));
        // First the listing, then the deletion with the code that was typed.
        Assert.Equal([$"SET @link = '{Token}', @confirm = '';\n{script}", $"SET @link = '{Token}', @confirm = '{Code}';\n{script}"], calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abcdef13")]
    [InlineData("abcdef12' OR '1'='1")]
    [InlineData("y")]
    public async Task WithoutTheCodeNothingIsDeleted(string answer)
    {
        var (exit, output, calls) = await RunAsync($"https://site.example.test/check/{Token}\n{answer}\n");
        Assert.Equal(1, exit);
        Assert.Contains("没有删除", output, StringComparison.Ordinal);
        Assert.Contains("@confirm = '';", Assert.Single(calls), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACheckThatCannotBeDeletedNowIsNotAskedAbout()
    {
        var (exit, output, calls) = await RunAsync($"https://site.example.test/check/{Token}\n{Code}\n", "| 没有删除任何数据 | 现在还不能删除：还在采集，等报告生成后再删。 |");
        Assert.Equal(1, exit);
        Assert.Contains("还在采集", output, StringComparison.Ordinal);
        Assert.Single(calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://site.example.test/check/\n")]
    [InlineData("https://site.example.test/check/0123456789abcdef\n")]
    [InlineData("https://site.example.test/check/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0\n")]
    [InlineData("https://site.example.test/other/0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n")]
    public async Task SomethingElseThanAReportLinkGoesNowhere(string input)
    {
        var (exit, output, calls) = await RunAsync(input);
        Assert.Equal(1, exit);
        Assert.Contains("没有完整的报告链接", output, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    // As an argument the shell would already have run what is hidden in the link.
    [Fact]
    public async Task ALinkOnTheCommandLineIsRefused()
    {
        var (exit, _, calls) = await RunAsync("", arguments: $"https://site.example.test/check/{Token}");
        Assert.Equal(2, exit);
        Assert.Empty(calls);
    }
}

/// <summary>
/// scripts/free-check-delete.sh 在真正的终端里：来信里多出来的行、夹带的控制字符和 Ctrl-C 都不能让运营人员的 shell 执行什么，结束后终端照常可用。
/// 单独一个类，好和其他用例同时跑：每个用例要等脚本收走剩下的输入，各几秒。
/// </summary>
public sealed class FreeCheckDeleteTerminalTests : FreeCheckDeleteShell
{
    /// <summary>
    /// 像运营人员那样在终端里执行：先有一个交互的 shell，从里面启动脚本；每一步等屏幕上出现某段文字，过一会儿再输入。
    /// 脚本结束后 shell 还在，留在终端里的文字会被它执行；最后核对什么都没有执行，终端的设置也和之前一样。
    /// </summary>
    private async Task<string> InTerminalAsync((string Shown, int Delay, string Typed)[] steps, string reply = Listing, int first = 0, int second = 0, bool nested = false)
    {
        // pendin only says that a line is waiting to be printed again (macOS); it comes and goes by itself.
        static string Settings(string file) => $"stty -a | tr ' ' '\\n' | grep -v pendin > {file}\n";
        File.WriteAllText(Path.Combine(folder.FullName, "outer.sh"), $"bash '{Script}'\n");
        string[] shell = ["bash", "--noprofile", "--norc", "-i"];
        var start = Start("script", OperatingSystem.IsMacOS() ? ["-q", "/dev/null", .. shell] : ["-q", "-c", string.Join(' ', shell), "/dev/null"], reply, first, second);
        foreach (var (name, value) in new[] { ("PS1", "ready> "), ("TERM", "dumb"), ("HISTFILE", "/dev/null"), ("BASH_SILENCE_DEPRECATION_WARNING", "1") }) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var screen = new StringBuilder();
        var reading = Task.Run(async () =>
        {
            var buffer = new char[4096];
            for (int count; (count = await process.StandardOutput.ReadAsync(buffer)) > 0;) lock (screen) screen.Append(buffer, 0, count);
        });
        string Screen() { lock (screen) return screen.ToString(); }
        async Task TypeAsync(string text)
        {
            await process.StandardInput.WriteAsync(text);
            await process.StandardInput.FlushAsync();
        }
        async Task UntilAsync(string text, int times = 1)
        {
            for (var i = 0; i < 300 && Screen().Split(text).Length <= times; i++) await Task.Delay(50);
            Assert.True(Screen().Split(text).Length > times, $"Not shown: {text}\n{Screen()}");
        }
        try
        {
            await UntilAsync("ready> ");
            await TypeAsync(Settings("before"));
            await UntilAsync("ready> ", 2);
            await TypeAsync(nested ? "bash outer.sh\n" : $"bash '{Script}'\n");
            foreach (var (shown, delay, typed) in steps)
            {
                await UntilAsync(shown);
                await Task.Delay(delay);
                await TypeAsync(typed);
            }
            await UntilAsync("ready> ", 3);
            // Time for the shell to run what may have been left behind.
            await Task.Delay(500);
            await TypeAsync(Settings("after"));
            await UntilAsync("ready> ", 4);
            await TypeAsync("exit\n");
            await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            await reading;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.False(Ran);
        Assert.Equal(File.ReadAllText(Path.Combine(folder.FullName, "before")), File.ReadAllText(Path.Combine(folder.FullName, "after")));
        return Screen();
    }

    // More was copied from the mail than the link. Lines that the script does not read stay in the terminal, and the operator's shell would run them.
    [Theory]
    [InlineData("\n")]
    [InlineData("\n\u0003touch ran\n")]
    [InlineData("\n\u001a\ntouch ran\n\u0019touch ran\n")]
    public async Task LinesPastedWithTheLinkAreNotRun(string end)
    {
        await InTerminalAsync([("粘贴报告链接", 0, $"请删除我的报告\nhttps://site.example.test/check/{Token}$(touch ran)\n\ntouch ran{end}"), ("核对品牌", 0, $"{Code}\n")]);
        Assert.Equal([$"SET @link = '{Token}', @confirm = '';", $"SET @link = '{Token}', @confirm = '{Code}';"], Calls.Select(call => call.Split('\n')[0]));
    }

    // Started by another script, which does not ignore Ctrl-Z itself: it must not reach that one either while the rest of the paste is collected.
    [Fact]
    public async Task CtrlZInALaterPartOfThePasteStopsNothing()
    {
        await InTerminalAsync([("粘贴报告链接", 0, $"https://site.example.test/check/{Token}\n"), ("粘贴报告链接", 500, "\u001a\ntouch ran\n"), ("核对品牌", 0, $"{Code}\n")], nested: true);
        Assert.Equal(2, Calls.Length);
    }

    // The last line was copied without its end, and Enter follows only when the second question is there: that cancels.
    [Fact]
    public async Task AnUnfinishedLastLineIsNotRunEither()
    {
        var screen = await InTerminalAsync([("粘贴报告链接", 0, $"请删除我的报告\nhttps://site.example.test/check/{Token}$(touch ran)"), ("核对品牌", 500, "\ntouch ran\n")]);
        Assert.Contains("没有删除。", screen, StringComparison.Ordinal);
        Assert.Contains("@confirm = '';", Assert.Single(Calls), StringComparison.Ordinal);
    }

    // The database is slow, nothing is on the screen, and the link is pasted once more. Then the script ends by itself.
    [Theory]
    [InlineData("https://site.example.test/check/$(touch ran)\n")]
    [InlineData("\u001a\ntouch ran\n")]
    public async Task WhatArrivesWhileTheListIsFetchedIsNotRun(string typed)
    {
        await InTerminalAsync([("粘贴报告链接", 0, $"https://site.example.test/check/{Token}\n"), ("粘贴报告链接", 1600, typed)], "| 没有删除任何数据 | 现在还不能删除：还在采集，等报告生成后再删。 |", first: 2);
        Assert.Single(Calls);
    }

    // The database goes on in its container whatever happens here, so Ctrl-C must not hide the result.
    [Fact]
    public async Task ADeletionThatHasBegunShowsItsResultInSpiteOfCtrlC()
    {
        var screen = await InTerminalAsync([("粘贴报告链接", 0, $"https://site.example.test/check/{Token}\n"), ("核对品牌", 0, $"{Code}\n"), ("正在删除", 500, "\u0003touch ran\n")], second: 2);
        Assert.True(File.Exists(Path.Combine(folder.FullName, "deleted")));
        Assert.Equal(3, screen.Split(Listing).Length);
    }
}
