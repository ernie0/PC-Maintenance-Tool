using System.Diagnostics;

namespace PcMaintenance.Mac.Core.Platform;

public sealed record CommandResult(int ExitCode, string Output, string Error, bool TimedOut);

/// <summary>執行 macOS 內建指令（system_profiler、diskutil、launchctl…）並取得輸出。測試時換成假的。</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class CommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        // 輸出固定用英文與 UTF-8，解析才不會因系統語言不同而失敗
        info.Environment["LC_ALL"] = "en_US.UTF-8";

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"無法執行 {file}");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(timeout);
        try { await process.WaitForExitAsync(window.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new CommandResult(-1, "", "", TimedOut: true);
        }
        return new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false), false);
    }
}
