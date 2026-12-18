using System;
using System.Threading;
using System.Windows;

namespace TaskScope;

public partial class AboutWindow : Window
{
    readonly Settings _settings;
    readonly Action<ReleaseInfo?> _onResult;
    ReleaseInfo? _release;
    CancellationTokenSource? _cts;

    /// <param name="known">A release the startup check already found, shown without checking again.</param>
    /// <param name="onResult">Told about each check's result, so the main window can show or hide its update button.</param>
    public AboutWindow(Settings settings, ReleaseInfo? known, Action<ReleaseInfo?> onResult)
    {
        InitializeComponent();
        _settings = settings;
        _onResult = onResult;
        AppImage.Source = IconCache.AppIcon(48);
        VersionText.Text = $"Version {Updater.CurrentVersionText} · {(Updater.IsInstalled ? "installed" : "portable")}";
        AutoCheck.IsChecked = settings.CheckForUpdates;
        if (known != null && Updater.IsNewer(known)) Show(known);
        else { StatusText.Text = "Click Check for updates to see if there is a newer version."; Loaded += (_, _) => Check_Click(this, new RoutedEventArgs()); }
        Closed += (_, _) => _cts?.Cancel();
    }

    async void Check_Click(object sender, RoutedEventArgs e)
    {
        CheckButton.IsEnabled = false;
        StatusText.Text = "Checking GitHub for a newer version…";
        try
        {
            var r = await Updater.GetLatestAsync();
            _settings.LastUpdateCheck = DateTime.UtcNow;
            _settings.Save();
            if (r != null && Updater.IsNewer(r)) { Show(r); _onResult(r); }
            else
            {
                _release = null;
                InstallButton.Visibility = SkipButton.Visibility = NotesBox.Visibility = Visibility.Collapsed;
                StatusText.Text = r == null ? "No releases are published yet." : $"You're up to date. The latest version is {r.Version.ToString(3)}.";
                _onResult(null);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Couldn't reach GitHub: " + ex.Message;
        }
        finally { CheckButton.IsEnabled = true; }
    }

    void Show(ReleaseInfo r)
    {
        _release = r;
        StatusText.Text = $"Version {r.Version.ToString(3)} is available. You have {Updater.CurrentVersionText}. " +
                          (Updater.IsInstalled ? "Update now runs its installer and restarts TaskScope."
                                               : "Update now replaces this exe with the new portable version and restarts TaskScope.");
        NotesBox.Text = string.IsNullOrWhiteSpace(r.Notes) ? "" : r.Notes.Trim();
        NotesBox.Visibility = NotesBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        InstallButton.Visibility = Visibility.Visible;
        SkipButton.Visibility = Visibility.Visible;
    }

    async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_release == null) return;
        InstallButton.IsEnabled = CheckButton.IsEnabled = SkipButton.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        StatusText.Text = $"Downloading version {_release.Version.ToString(3)}…";
        _cts = new CancellationTokenSource();
        try
        {
            await Updater.PrepareAndLaunchAsync(_release, new Progress<double>(p => Progress.Value = p), _cts.Token);
            StatusText.Text = "Restarting TaskScope…";
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Progress.Visibility = Visibility.Collapsed;
            StatusText.Text = "The update didn't install: " + ex.Message;
            InstallButton.IsEnabled = CheckButton.IsEnabled = SkipButton.IsEnabled = true;
        }
    }

    void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_release == null) return;
        _settings.SkippedVersion = _release.Version.ToString(3);
        _settings.Save();
        _onResult(null);
        Close();
    }

    void AutoCheck_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckForUpdates = AutoCheck.IsChecked == true;
        _settings.Save();
    }

    void Repo_Click(object sender, RoutedEventArgs e) => Updater.OpenUrl(Updater.RepoUrl);
    void Releases_Click(object sender, RoutedEventArgs e) => Updater.OpenUrl(Updater.ReleasesUrl);
    void Issues_Click(object sender, RoutedEventArgs e) => Updater.OpenUrl(Updater.RepoUrl + "/issues");
    void Close_Click(object sender, RoutedEventArgs e) => Close();
}
