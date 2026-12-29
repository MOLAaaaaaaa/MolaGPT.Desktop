using Avalonia;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using MolaGPT.App.Views;
using MolaGPT.CrashReporter;
using MolaGPT.Storage;

namespace MolaGPT.App.Infrastructure;

public sealed class CrashReporterUiApp : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        RequestedThemeVariant = ReadSavedThemeVariant();
    }

    private static ThemeVariant ReadSavedThemeVariant()
    {
        try
        {
            var path = MolaGptDatabase.DefaultPath();
            if (!File.Exists(path)) return ThemeVariant.Default;
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = 'theme_mode' LIMIT 1";
            var raw = cmd.ExecuteScalar() as string;
            return raw?.Trim().ToLowerInvariant() switch
            {
                "dark" => ThemeVariant.Dark,
                "light" => ThemeVariant.Light,
                _ => ThemeVariant.Default
            };
        }
        catch
        {
            return ThemeVariant.Default;
        }
    }
}

/// <summary>
/// Shows <see cref="CrashReportWindow"/> in the crash-reporter process, after the
/// app has exited. Avalonia can be set up once per process; a reporter process
/// presents at most one report.
/// </summary>
internal sealed class CrashReportPresenter : ICrashReportPresenter
{
    private static bool _initialized;

    public CrashReportAction Show(CrashReportContext context)
    {
        try
        {
            if (!_initialized)
            {
                // Same platform options as the app, so MolaWindow's chrome behaves identically.
                Program.ConfigurePlatform(AppBuilder.Configure<CrashReporterUiApp>()).SetupWithoutStarting();
                _initialized = true;
            }

            var window = new CrashReportWindow(context);
            using var closed = new CancellationTokenSource();
            window.Closed += (_, _) => closed.Cancel();
            window.Show();
            window.Activate();
            Dispatcher.UIThread.MainLoop(closed.Token);
            return window.Result;
        }
        catch (Exception ex)
        {
            // No usable UI (no desktop session, GPU/driver failure…). The report is
            // already on disk and remains available through --show / --export.
            Console.Error.WriteLine($"Crash UI could not be shown: {ex.Message}");
            return CrashReportAction.Exit;
        }
    }
}
