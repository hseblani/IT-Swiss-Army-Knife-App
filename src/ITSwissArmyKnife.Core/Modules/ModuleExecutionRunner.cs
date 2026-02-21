using System.Diagnostics;
using System.Globalization;

namespace ITSwissArmyKnife.Core.Modules;

public sealed record ModuleExecutionOutput(bool IsError, string Text, DateTimeOffset Timestamp);

public sealed record ModuleExecutionResult(
    int ExitCode,
    bool WasCanceled,
    bool TimedOut,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt);

public sealed class ModuleExecutionRunner
{
    public async Task<ModuleExecutionResult> RunAsync(
        ModuleDefinition module,
        IReadOnlyDictionary<string, object?> parameters,
        Action<ModuleExecutionOutput>? onOutput,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(parameters);

        if (!module.RunScriptExists)
        {
            throw new FileNotFoundException("Module run script not found.", module.RunScriptPath);
        }

        var processStartInfo = BuildProcessStartInfo(module, parameters);
        using var process = new Process
        {
            StartInfo = processStartInfo,
            EnableRaisingEvents = true
        };

        var stdoutCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is null)
            {
                stdoutCompleted.TrySetResult(true);
                return;
            }

            onOutput?.Invoke(new ModuleExecutionOutput(false, args.Data, DateTimeOffset.UtcNow));
        };

        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is null)
            {
                stderrCompleted.TrySetResult(true);
                return;
            }

            onOutput?.Invoke(new ModuleExecutionOutput(true, args.Data, DateTimeOffset.UtcNow));
        };

        process.Exited += (_, _) =>
        {
            exited.TrySetResult(process.ExitCode);
        };

        var startedAt = DateTimeOffset.UtcNow;
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start module process.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutSource = timeout is { } timeoutValue && timeoutValue > TimeSpan.Zero
            ? new CancellationTokenSource(timeoutValue)
            : null;
        using var linkedSource = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        using var registration = linkedSource.Token.Register(() => TryTerminate(process));

        var exitCode = await exited.Task.ConfigureAwait(false);
        await Task.WhenAll(stdoutCompleted.Task, stderrCompleted.Task).ConfigureAwait(false);

        return new ModuleExecutionResult(
            ExitCode: exitCode,
            WasCanceled: linkedSource.IsCancellationRequested,
            TimedOut: timeoutSource?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested,
            StartedAt: startedAt,
            FinishedAt: DateTimeOffset.UtcNow);
    }

    private static ProcessStartInfo BuildProcessStartInfo(ModuleDefinition module, IReadOnlyDictionary<string, object?> parameters)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = ResolveShellExecutable(module.Shell),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        processStartInfo.ArgumentList.Add("-NoProfile");
        processStartInfo.ArgumentList.Add("-File");
        processStartInfo.ArgumentList.Add(module.RunScriptPath);

        foreach (var parameter in parameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Key))
            {
                continue;
            }

            processStartInfo.ArgumentList.Add($"-{parameter.Key}");
            if (parameter.Value is not null)
            {
                processStartInfo.ArgumentList.Add(ConvertParameterValue(parameter.Value));
            }
        }

        return processStartInfo;
    }

    private static string ResolveShellExecutable(string shell)
    {
        if (string.IsNullOrWhiteSpace(shell))
        {
            return "pwsh";
        }

        return shell.Trim().ToLowerInvariant() switch
        {
            "powershell" => "powershell",
            "pwsh" => "pwsh",
            _ => shell.Trim()
        };
    }

    private static string ConvertParameterValue(object value)
    {
        return value switch
        {
            bool booleanValue => booleanValue ? "$true" : "$false",
            DateTime dateTimeValue => dateTimeValue.ToString("o", CultureInfo.InvariantCulture),
            DateTimeOffset dateTimeOffsetValue => dateTimeOffsetValue.ToString("o", CultureInfo.InvariantCulture),
            IFormattable formattableValue => formattableValue.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // no-op; cancellation best effort
        }
    }
}
