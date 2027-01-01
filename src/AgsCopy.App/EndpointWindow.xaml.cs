using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgsCopy.Core.Ipc;
using Microsoft.Win32;

namespace AgsCopy.App;

/// <summary>
/// One source or destination of a job: path, account, access check and a look at the folder. Edits a
/// copy; the job gets it only on OK.
/// </summary>
public partial class EndpointWindow : Window
{
    private const int ListingRows = 12;

    private readonly EndpointViewModel _ep;
    private readonly Guid? _jobId;
    private readonly bool _isDestination;

    /// <param name="showFolder">A source of a job with several sources: its folder in the destinations.</param>
    public EndpointWindow(EndpointViewModel ep, Guid? jobId, bool isDestination, bool isNew, bool showFolder)
    {
        InitializeComponent();
        _ep = ep;
        _jobId = jobId;
        _isDestination = isDestination;
        DataContext = ep;
        Title = Heading.Text = Loc.T(isDestination
            ? isNew ? "endpoint.destination.new" : "endpoint.destination.edit"
            : isNew ? "endpoint.source.new" : "endpoint.source.edit");
        HintText.Text = Loc.T(isDestination ? "destination.hint" : "source.hint");
        FolderPanel.Visibility = showFolder ? Visibility.Visible : Visibility.Collapsed;
        // An Azure VM is only ever a source: its button shows there alone (bound to the window's Tag).
        Tag = isDestination ? Visibility.Collapsed : Visibility.Visible;
        // The password box cannot be bound: show what was typed for this endpoint in this session.
        Loaded += async (_, _) =>
        {
            if (Ui.FindChild<PasswordBox>(Editor) is { } box) box.Password = ep.Password;
            try
            {
                await NetworkSession.RefreshAsync();
                ep.AccountsChanged();
            }
            catch (Exception)
            {
                // The menu then offers the service's own account and a typed one.
            }
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (!PathUtil.IsAbsolute(_ep.Path))
        {
            Ui.Error(this, Loc.T(_isDestination ? "val.destination" : "val.source"));
            return;
        }
        DialogResult = true;
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("endpoint.browse.title") };
        if (Directory.Exists(_ep.Path)) dialog.InitialDirectory = _ep.Path;
        if (dialog.ShowDialog(this) == true) _ep.Path = dialog.FolderName;
    }

    /// <summary>A OneDrive or SharePoint folder, chosen with an account of the service (added there if needed).</summary>
    private void M365_Click(object sender, RoutedEventArgs e)
    {
        var w = new M365Window(_ep.M365Account, _isDestination) { Owner = this };
        if (w.ShowDialog() != true || w.Choice is not { } c || w.AccountId == null) return;
        _ep.SetM365(w.AccountId, c.DriveId ?? c.Id, c.DriveName, c.Path ?? "");
    }

    /// <summary>The network accounts: add or change one, and pick it for this share.</summary>
    private void NetworkAccounts_Click(object sender, RoutedEventArgs e)
    {
        var w = new NetworkAccountsWindow(_ep.NetworkAccount, choose: true) { Owner = this };
        var chosen = w.ShowDialog() == true ? w.Chosen : null;
        _ep.AccountsChanged();
        if (chosen != null) _ep.NetworkChoice = chosen;
    }

    /// <summary>An Azure VM, backed up as disk images, with an app account of the service.</summary>
    private async void AzureVm_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureVmAddonAsync((Button)sender)) return;
        var w = new AzureVmWindow(_ep.M365Account, _ep.IsAzureVm ? _ep.Path : null) { Owner = this };
        if (w.ShowDialog() != true || w.AccountId == null || w.Path == null) return;
        _ep.SetAzureVm(w.AccountId, w.Path);
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not PasswordBox box || box.Password == _ep.Password) return;
        _ep.Password = box.Password;
        _ep.TestResult = "";
    }

    private void ChooseKey_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = Loc.T("endpoint.key.title"), Filter = Loc.T("endpoint.key.filter") };
        var ssh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (Directory.Exists(ssh)) dialog.InitialDirectory = ssh;
        if (dialog.ShowDialog(this) != true) return;
        var info = new FileInfo(dialog.FileName);
        if (info.Length > 64 * 1024)
        {
            Ui.Error(this, Loc.T("endpoint.key.toobig"));
            return;
        }
        _ep.SetPrivateKey(File.ReadAllText(info.FullName), info.Name);
    }

    private void RemoveKey_Click(object sender, RoutedEventArgs e) => _ep.ClearPrivateKey();

    private void UseMapped_Click(object sender, RoutedEventArgs e)
    {
        if (_ep.MappedUnc is { } unc) _ep.Path = unc;
    }

    /// <summary>First folders and files, as the service reads them with the endpoint's account.</summary>
    private async Task ShowListingAsync()
    {
        var list = await PipeClient.CallAsync<PathListResult>(Commands.ListPath, new PathListRequest
        {
            Endpoint = _ep.ToEndpoint(),
            JobId = _jobId,
            IsDestination = _isDestination,
        }, TimeSpan.FromMinutes(1));
        if (list is not { Ok: true, Exists: true }) return;
        if (list.Total == 0)
        {
            _ep.ShowListing([new ListingItem("", Loc.T("endpoint.empty"), "")], 0);
            return;
        }
        var items = list.Entries
            .OrderBy(x => !x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(ListingRows)
            .Select(x => new ListingItem(x.IsDirectory ? "" : "", x.Name, x.IsDirectory ? "" : Fmt.Bytes(x.Size)));
        _ep.ShowListing(items, list.Total - Math.Min(list.Total, ListingRows));
    }

    /// <summary>
    /// VM backups are an add-on the MSI leaves out: when it is missing, offers to install it (the service downloads the
    /// package of its own version and checks it) before the VM can be chosen.
    /// </summary>
    private async Task<bool> EnsureVmAddonAsync(Button button)
    {
        try
        {
            var vm = (await PipeClient.CallAsync<List<AddonInfo>>(Commands.AddonsList) ?? []).FirstOrDefault(a => a.Name == "vm");
            if (vm is null or { Installed: true }) return true;
            if (!vm.Available)
            {
                MessageBox.Show(this, Loc.T(AppPaths.Portable ? "err.addon.portable" : "err.addon.nopin"), "AGS-Copy", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            if (MessageBox.Show(this, Loc.T("addon.install.ask"), "AGS-Copy", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
            button.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            var installed = await PipeClient.CallAsync<AddonInfo>(Commands.AddonInstall, new AddonInstallRequest { Name = "vm" }, TimeSpan.FromMinutes(10));
            MessageBox.Show(this, Loc.F("addon.install.done", Loc.T("addon.vm"), installed?.Version ?? ""), "AGS-Copy", MessageBoxButton.OK, MessageBoxImage.Information);
            return installed?.Installed == true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Ui.Describe(ex), "AGS-Copy", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            Mouse.OverrideCursor = null;
            button.IsEnabled = true;
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        _ep.TestOk = null;
        _ep.TestResult = Loc.T("endpoint.testing");
        try
        {
            var result = await PipeClient.CallAsync<PathTestResult>(Commands.TestPath, new PathTestRequest
            {
                Endpoint = _ep.ToEndpoint(),
                JobId = _jobId,
                IsDestination = _isDestination,
            }, TimeSpan.FromMinutes(1));
            _ep.TestOk = result?.Ok;
            _ep.TestResult = result?.Message ?? "";
            // First contact with an SFTP server: record its key; runs will accept only that one.
            if (result?.HostKey != null && _ep.IsSftp) _ep.HostKey = result.HostKey;
            if (result?.Ok == true) await ShowListingAsync();
        }
        catch (Exception ex)
        {
            _ep.TestOk = false;
            _ep.TestResult = Ui.Describe(ex);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }
}
