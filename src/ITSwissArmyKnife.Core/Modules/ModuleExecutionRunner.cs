using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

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
    private static readonly Regex ParamBlockStartRegex = new(@"(?im)^\s*param\s*\(", RegexOptions.Compiled);
    private static readonly Regex ParamDeclarationRegex = new(
        @"(?im)^\s*(?<prefix>(?:\[[^\]]+\]\s*)*)\$(?<name>[A-Za-z_][A-Za-z0-9_]*)\b",
        RegexOptions.Compiled);
    private static readonly Regex BracketTokenRegex = new(@"\[(?<token>[^\]]+)\]", RegexOptions.Compiled);

    private static readonly Dictionary<string, string> ParameterAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // Legacy module.json -> script param differences in the existing catalog
        ["showhops"] = "ShowHopStatus",
        ["offlinewindowspath"] = "OfflineWinDir"
    };

    private const string WrapperScriptContent =
"""
param(
    [Parameter(Mandatory=$true)][string]$ScriptPath,
    [Parameter(Mandatory=$true)][string]$ParamsPath
)

$ErrorActionPreference = "Stop"
$paramsTable = @{}

function ConvertTo-Hashtable([object]$Value) {
    if ($null -eq $Value) { return $null }

    if ($Value -is [System.Collections.IDictionary]) {
        $result = @{}
        foreach ($key in $Value.Keys) {
            $result[$key] = ConvertTo-Hashtable $Value[$key]
        }
        return $result
    }

    if ($Value -is [System.Collections.IEnumerable] -and -not ($Value -is [string])) {
        $list = @()
        foreach ($item in $Value) {
            $list += ,(ConvertTo-Hashtable $item)
        }
        return ,$list
    }

    if ($Value -is [psobject]) {
        $result = @{}
        foreach ($property in $Value.PSObject.Properties) {
            $result[$property.Name] = ConvertTo-Hashtable $property.Value
        }
        return $result
    }

    return $Value
}

if (Test-Path -LiteralPath $ParamsPath) {
    $json = Get-Content -Raw -LiteralPath $ParamsPath
    if (-not [string]::IsNullOrWhiteSpace($json)) {
        $paramsObject = ConvertFrom-Json -InputObject $json
        $paramsTable = ConvertTo-Hashtable $paramsObject
        if ($null -eq $paramsTable) { $paramsTable = @{} }
    }
}

& $ScriptPath @paramsTable
""";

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

        var boundParameters = BuildBoundParameters(module, parameters);
        var paramsPath = WriteParametersPayload(boundParameters);

        try
        {
            var processStartInfo = BuildProcessStartInfo(module, paramsPath);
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

                onOutput?.Invoke(new ModuleExecutionOutput(false, args.Data, DateTimeOffset.Now));
            };

            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data is null)
                {
                    stderrCompleted.TrySetResult(true);
                    return;
                }

                onOutput?.Invoke(new ModuleExecutionOutput(true, args.Data, DateTimeOffset.Now));
            };

            process.Exited += (_, _) => exited.TrySetResult(process.ExitCode);

            var startedAt = DateTimeOffset.UtcNow;
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException("Failed to start module process.");
                }
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
            {
                throw new InvalidOperationException(
                    $"Unable to start shell executable '{processStartInfo.FileName}'. " +
                    "Install PowerShell 7 (pwsh) or ensure Windows PowerShell is available on this machine.",
                    ex);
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
        finally
        {
            TryDeleteFile(paramsPath);
        }
    }

    private static ProcessStartInfo BuildProcessStartInfo(
        ModuleDefinition module,
        string paramsPath)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = ResolveShellExecutable(module.Shell),
            WorkingDirectory = Directory.Exists(module.ModuleDirectory)
                ? module.ModuleDirectory
                : Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        processStartInfo.ArgumentList.Add("-NoProfile");
        processStartInfo.ArgumentList.Add("-ExecutionPolicy");
        processStartInfo.ArgumentList.Add("Bypass");
        processStartInfo.ArgumentList.Add("-File");
        processStartInfo.ArgumentList.Add(GetOrCreateWrapperScriptPath());
        processStartInfo.ArgumentList.Add("-ScriptPath");
        processStartInfo.ArgumentList.Add(module.RunScriptPath);
        processStartInfo.ArgumentList.Add("-ParamsPath");
        processStartInfo.ArgumentList.Add(paramsPath);

        return processStartInfo;
    }

    private static IReadOnlyList<BoundParameter> BuildBoundParameters(
        ModuleDefinition module,
        IReadOnlyDictionary<string, object?> providedParameters)
    {
        var scriptParameters = GetScriptParameters(module.RunScriptPath);
        if (scriptParameters.Count == 0)
        {
            // Script declares no param block; avoid passing manifest params.
            return Array.Empty<BoundParameter>();
        }

        var scriptByName = scriptParameters.ToDictionary(parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
        var scriptByNormalizedName = scriptParameters
            .GroupBy(parameter => parameter.NormalizedName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Name, StringComparer.OrdinalIgnoreCase);

        var bound = new Dictionary<string, BoundParameter>(StringComparer.OrdinalIgnoreCase);
        var checkboxNames = module.Parameters
            .Where(parameter =>
                !string.IsNullOrWhiteSpace(parameter.Name)
                && parameter.Type is not null
                && parameter.Type.Equals("checkbox", StringComparison.OrdinalIgnoreCase))
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var provided in providedParameters)
        {
            if (string.IsNullOrWhiteSpace(provided.Key))
            {
                continue;
            }

            var targetName = ResolveTargetParameterName(
                provided.Key,
                scriptParameters,
                scriptByName,
                scriptByNormalizedName);
            if (targetName is null)
            {
                continue;
            }

            var targetParameter = scriptByName[targetName];
            if (provided.Value is string stringValue
                && string.IsNullOrWhiteSpace(stringValue)
                && !IsStringType(targetParameter.TypeName))
            {
                // Let script defaults handle empty values for non-string types.
                continue;
            }

            var convertedValue = ConvertToParameterValue(
                provided.Value,
                targetParameter.TypeName,
                checkboxNames.Contains(provided.Key));

            bound[targetName] = new BoundParameter(targetName, targetParameter.TypeName, convertedValue);
        }

        // Legacy create-user flow: if OfflineWinDir is set, force OfflineMode for script compatibility.
        if (module.Id.Equals("user-create", StringComparison.OrdinalIgnoreCase)
            && scriptByName.ContainsKey("OfflineMode")
            && scriptByName.ContainsKey("OfflineWinDir")
            && bound.TryGetValue("OfflineWinDir", out var offlineWinDirParameter)
            && !string.IsNullOrWhiteSpace(offlineWinDirParameter.Value?.ToString()))
        {
            bound["OfflineMode"] = new BoundParameter("OfflineMode", scriptByName["OfflineMode"].TypeName, true);
        }

        return bound.Values.ToArray();
    }

    private static string WriteParametersPayload(IReadOnlyList<BoundParameter> parameters)
    {
        var payload = parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Value, StringComparer.OrdinalIgnoreCase);
        var json = JsonSerializer.Serialize(payload);

        var path = Path.Combine(Path.GetTempPath(), $"itsak-params-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string? ResolveTargetParameterName(
        string providedName,
        IReadOnlyList<ScriptParameter> scriptParameters,
        IReadOnlyDictionary<string, ScriptParameter> scriptByName,
        IReadOnlyDictionary<string, string> scriptByNormalizedName)
    {
        if (scriptByName.TryGetValue(providedName, out var exact))
        {
            return exact.Name;
        }

        var normalizedProvidedName = NormalizeParameterName(providedName);
        if (ParameterAliases.TryGetValue(normalizedProvidedName, out var aliasTarget)
            && scriptByName.TryGetValue(aliasTarget, out var alias))
        {
            return alias.Name;
        }

        if (scriptByNormalizedName.TryGetValue(normalizedProvidedName, out var normalizedTarget))
        {
            return normalizedTarget;
        }

        // Conservative fuzzy fallback for minor naming drift (e.g., ShowHops vs ShowHopStatus).
        var candidates = scriptParameters
            .Where(parameter =>
                parameter.NormalizedName.StartsWith(normalizedProvidedName, StringComparison.OrdinalIgnoreCase)
                || normalizedProvidedName.StartsWith(parameter.NormalizedName, StringComparison.OrdinalIgnoreCase))
            .Select(parameter => parameter.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static bool IsStringType(string typeName)
    {
        return typeName.Equals("String", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("System.String", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBooleanType(string typeName)
    {
        return typeName.Equals("Boolean", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("System.Boolean", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("Bool", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("Switch", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("SwitchParameter", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("System.Management.Automation.SwitchParameter", StringComparison.OrdinalIgnoreCase);
    }

    private static object? ConvertToParameterValue(object? value, string typeName, bool manifestIndicatesCheckbox)
    {
        if (IsBooleanType(typeName))
        {
            return ConvertToBooleanValue(value);
        }

        if (manifestIndicatesCheckbox && !IsStringType(typeName))
        {
            // Keep checkbox semantics consistent even when script metadata is incomplete.
            return ConvertToBooleanValue(value);
        }

        return value;
    }

    private static bool ConvertToBooleanValue(object? value)
    {
        if (value is null)
        {
            return false;
        }

        if (value is bool booleanValue)
        {
            return booleanValue;
        }

        if (value is string stringValue)
        {
            if (bool.TryParse(stringValue, out var parsedBool))
            {
                return parsedBool;
            }

            if (int.TryParse(stringValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
            {
                return parsedInt != 0;
            }

            return !string.IsNullOrWhiteSpace(stringValue);
        }

        if (value is IConvertible convertible)
        {
            try
            {
                return convertible.ToBoolean(CultureInfo.InvariantCulture);
            }
            catch
            {
                // fallback below
            }
        }

        return true;
    }

    private static IReadOnlyList<ScriptParameter> GetScriptParameters(string scriptPath)
    {
        if (!File.Exists(scriptPath))
        {
            return Array.Empty<ScriptParameter>();
        }

        string scriptText;
        try
        {
            scriptText = File.ReadAllText(scriptPath);
        }
        catch
        {
            return Array.Empty<ScriptParameter>();
        }

        var startMatch = ParamBlockStartRegex.Match(scriptText);
        if (!startMatch.Success)
        {
            return Array.Empty<ScriptParameter>();
        }

        var openParenIndex = scriptText.IndexOf('(', startMatch.Index);
        if (openParenIndex < 0)
        {
            return Array.Empty<ScriptParameter>();
        }

        var closeParenIndex = FindMatchingCloseParenthesis(scriptText, openParenIndex);
        if (closeParenIndex <= openParenIndex)
        {
            return Array.Empty<ScriptParameter>();
        }

        var paramBlockBody = scriptText.Substring(openParenIndex + 1, closeParenIndex - openParenIndex - 1);
        var matches = ParamDeclarationRegex.Matches(paramBlockBody);

        var parameters = new List<ScriptParameter>();
        foreach (Match match in matches)
        {
            var name = match.Groups["name"].Value;
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (parameters.Any(parameter => parameter.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var type = ExtractParameterType(match.Groups["prefix"].Value);

            parameters.Add(new ScriptParameter(name, NormalizeParameterName(name), type));
        }

        return parameters;
    }

    private static int FindMatchingCloseParenthesis(string text, int openParenIndex)
    {
        var depth = 0;
        var inSingleQuotes = false;
        var inDoubleQuotes = false;
        var escaped = false;

        for (var index = openParenIndex; index < text.Length; index++)
        {
            var character = text[index];

            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inDoubleQuotes && character == '`')
            {
                escaped = true;
                continue;
            }

            if (character == '\'' && !inDoubleQuotes)
            {
                inSingleQuotes = !inSingleQuotes;
                continue;
            }

            if (character == '"' && !inSingleQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
                continue;
            }

            if (inSingleQuotes || inDoubleQuotes)
            {
                continue;
            }

            if (character == '(')
            {
                depth++;
                continue;
            }

            if (character == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static string NormalizeTypeName(string rawType)
    {
        var trimmed = rawType.Trim();
        var nullableTrimmed = trimmed.TrimEnd('?');
        var genericMarkerIndex = nullableTrimmed.IndexOf('[');
        return genericMarkerIndex >= 0
            ? nullableTrimmed[..genericMarkerIndex]
            : nullableTrimmed;
    }

    private static string ExtractParameterType(string rawPrefix)
    {
        if (string.IsNullOrWhiteSpace(rawPrefix))
        {
            return "Object";
        }

        var tokens = BracketTokenRegex.Matches(rawPrefix)
            .Select(match => match.Groups["token"].Value.Trim())
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .ToArray();

        for (var index = tokens.Length - 1; index >= 0; index--)
        {
            var token = tokens[index];
            if (token.Contains('('))
            {
                continue;
            }

            return NormalizeTypeName(token);
        }

        return "Object";
    }

    private static string NormalizeParameterName(string name)
    {
        var chars = name
            .Trim()
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray();

        return new string(chars);
    }

    private static string ResolveShellExecutable(string shell)
    {
        var normalizedShell = NormalizeShellName(shell);

        foreach (var candidate in GetShellCandidates(normalizedShell))
        {
            if (TryResolveExecutablePath(candidate, out var resolvedPath))
            {
                return resolvedPath;
            }
        }

        return normalizedShell switch
        {
            "powershell" => "powershell.exe",
            "pwsh" => "pwsh.exe",
            _ => shell.Trim()
        };
    }

    private static string NormalizeShellName(string shell)
    {
        if (string.IsNullOrWhiteSpace(shell))
        {
            return "pwsh";
        }

        var lowered = shell.Trim().ToLowerInvariant();
        var compact = new string(lowered.Where(char.IsLetterOrDigit).ToArray());
        return compact switch
        {
            "windowspowershell" => "powershell",
            "windowspowershellv10" => "powershell",
            "powershell" => "powershell",
            "powershellexe" => "powershell",
            "pwsh" => "pwsh",
            "pwshexe" => "pwsh",
            _ => lowered
        };
    }

    private static IEnumerable<string> GetShellCandidates(string normalizedShell)
    {
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var defaultWindowsPowerShell = Path.Combine(windowsDirectory, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");

        if (normalizedShell == "pwsh")
        {
            yield return "pwsh.exe";
            yield return "pwsh";
            yield return "powershell.exe";
            yield return "powershell";
            yield return defaultWindowsPowerShell;
            yield break;
        }

        if (normalizedShell == "powershell")
        {
            yield return "powershell.exe";
            yield return "powershell";
            yield return defaultWindowsPowerShell;
            yield return "pwsh.exe";
            yield return "pwsh";
            yield break;
        }

        yield return normalizedShell;
    }

    private static bool TryResolveExecutablePath(string candidate, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        if (Path.IsPathFullyQualified(candidate))
        {
            if (File.Exists(candidate))
            {
                resolvedPath = candidate;
                return true;
            }

            return false;
        }

        var hasExtension = Path.HasExtension(candidate);
        var pathEntries = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var pathEntry in pathEntries)
        {
            if (string.IsNullOrWhiteSpace(pathEntry))
            {
                continue;
            }

            var directPath = Path.Combine(pathEntry, candidate);
            if (File.Exists(directPath))
            {
                resolvedPath = directPath;
                return true;
            }

            if (hasExtension)
            {
                continue;
            }

            var exePath = directPath + ".exe";
            if (File.Exists(exePath))
            {
                resolvedPath = exePath;
                return true;
            }
        }

        return false;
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

    private static string GetOrCreateWrapperScriptPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), "itsak-app");
        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, "invoke-module.ps1");
        if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), WrapperScriptContent, StringComparison.Ordinal))
        {
            File.WriteAllText(path, WrapperScriptContent);
        }

        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best effort
        }
    }

    private sealed record ScriptParameter(string Name, string NormalizedName, string TypeName);

    private sealed record BoundParameter(string Name, string TypeName, object? Value);
}
