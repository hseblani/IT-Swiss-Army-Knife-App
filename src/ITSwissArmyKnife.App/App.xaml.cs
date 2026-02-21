using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;

namespace ITSwissArmyKnife.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private const string SkipAdminPromptArg = "--itsak-skip-admin-prompt";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (ShouldRelaunchAsAdministrator(e.Args))
        {
            Shutdown();
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static bool ShouldRelaunchAsAdministrator(IReadOnlyList<string> args)
    {
        if (args.Any(arg => string.Equals(arg, SkipAdminPromptArg, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var isRunningAsAdministrator = IsRunningAsAdministrator();

        const string promptMessage =
            "Some modules require Administrator privileges.\n\n"
            + "Do you want to relaunch IT Swiss-Army Knife as Administrator?\n\n"
            + "Yes: restart as Administrator.\n"
            + "No: continue in normal mode.";

        var response = MessageBox.Show(
            promptMessage,
            "Run As Administrator",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            isRunningAsAdministrator ? MessageBoxResult.No : MessageBoxResult.Yes);

        if (response != MessageBoxResult.Yes)
        {
            return false;
        }

        if (isRunningAsAdministrator)
        {
            return false;
        }

        try
        {
            RelaunchAsAdministrator(args);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MessageBox.Show(
                "Administrator launch was canceled. Continuing in normal mode.",
                "Elevation Canceled",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return false;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Failed to start elevated process: {ex.Message}\n\nContinuing in normal mode.",
                "Elevation Failed",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
    }

    private static bool IsRunningAsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static void RelaunchAsAdministrator(IReadOnlyList<string> args)
    {
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new InvalidOperationException("Unable to determine current executable path.");
        }

        var relaunchArgs = args
            .Where(arg => !string.Equals(arg, SkipAdminPromptArg, StringComparison.OrdinalIgnoreCase))
            .Concat([SkipAdminPromptArg])
            .ToArray();

        var argumentString = string.Join(" ", relaunchArgs.Select(QuoteArgument));
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = argumentString,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.CurrentDirectory
        };

        _ = Process.Start(startInfo) ?? throw new InvalidOperationException("Elevated process did not start.");
    }

    private static string QuoteArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        if (!value.Any(char.IsWhiteSpace) && !value.Contains('"'))
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }
}
