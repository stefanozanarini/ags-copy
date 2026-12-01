using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgsCopy.Core.Ipc;
using Microsoft.Identity.Client;

namespace AgsCopy.App;

/// <summary>A place of the picker; its children are read from the service when it is first opened.</summary>
public sealed class M365NodeViewModel : ObservableObject
{
    private readonly Func<M365NodeViewModel, Task>? _load;
    private bool _expanded;
    private bool _loaded;

    public M365NodeViewModel(M365Node node, Func<M365NodeViewModel, Task>? load)
    {
        Node = node;
        _load = load;
        // A placeholder, so the tree shows the arrow before the children are known.
        if (load != null) Children.Add(Placeholder());
    }

    private M365NodeViewModel(string text) => Node = new M365Node { Name = text };

    private static M365NodeViewModel Placeholder() => new(Loc.T("m365.loading"));

    public M365Node Node { get; }
    public string Name => Node.Name;

    public string Glyph => Node.Kind switch
    {
        _ when Node.Id.Length == 0 => "",
        M365NodeKind.Group when Node.Id == M365Groups.MyDrive => "",
        M365NodeKind.Group when Node.Id == M365Groups.UserDrives => "",
        M365NodeKind.Group or M365NodeKind.Site => "",
        M365NodeKind.Drive => "",
        _ => "",
    };

    public ObservableCollection<M365NodeViewModel> Children { get; } = [];

    public bool IsExpanded
    {
        get => _expanded;
        set
        {
            if (!Set(ref _expanded, value) || !value || _loaded || _load == null) return;
            _loaded = true;
            _ = _load(this);
        }
    }

    /// <summary>Reads the children again (a new search) when the node is opened next, or now if it is open.</summary>
    public void Reload()
    {
        _loaded = false;
        Children.Clear();
        Children.Add(Placeholder());
        if (_expanded)
        {
            _loaded = true;
            _ = _load?.Invoke(this);
        }
        else
        {
            IsExpanded = true;
        }
    }

    public void Show(IEnumerable<M365NodeViewModel> children, string? empty)
    {
        Children.Clear();
        foreach (var c in children) Children.Add(c);
        if (Children.Count == 0 && empty != null) Children.Add(new M365NodeViewModel(empty));
    }
}

/// <summary>Row of the account list.</summary>
public sealed record M365AccountRow(M365Account Account)
{
    public string Text => Account.NeedsSignIn ? Loc.F("m365.account.needssignin", Account.Label) : Account.Label;
}

/// <summary>
/// Chooses a OneDrive or SharePoint folder: the account (added here with a sign-in, or with the app's certificate),
/// then the user's OneDrive or a site, its document library and a folder. The service reads all of it.
/// </summary>
public partial class M365Window : Window
{
    private CancellationTokenSource? _signIn;

    /// <summary>What was chosen, on OK.</summary>
    public string? AccountId { get; private set; }
    public M365Node? Choice { get; private set; }

    private readonly bool _isDestination;

    /// <param name="isDestination">A destination cannot use a read-only account.</param>
    public M365Window(string? accountId, bool isDestination)
    {
        InitializeComponent();
        _isDestination = isDestination;
        TenantBox.Text = UserSettings.Current.M365TenantId ?? "";
        ClientBox.Text = UserSettings.Current.M365ClientId ?? "";
        Loaded += async (_, _) => await LoadAccountsAsync(accountId);
        Closed += (_, _) => _signIn?.Cancel();
    }

    private M365Account? Account => (AccountBox.SelectedItem as M365AccountRow)?.Account;

    private async Task LoadAccountsAsync(string? select)
    {
        try
        {
            var accounts = await M365Session.RefreshAsync();
            AccountBox.ItemsSource = accounts.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).Select(a => new M365AccountRow(a)).ToList();
            AccountBox.SelectedItem = AccountBox.Items.Cast<M365AccountRow>().FirstOrDefault(r => r.Account.Id == select) ?? AccountBox.Items.Cast<M365AccountRow>().FirstOrDefault();
            if (accounts.Count == 0) AddPanel.Visibility = Visibility.Visible;
            ShowAccount();
        }
        catch (Exception e)
        {
            Ui.Error(this, e);
        }
    }

    private void Account_Changed(object sender, SelectionChangedEventArgs e)
    {
        ShowAccount();
        Choose(null);
        Tree.ItemsSource = null;
        if (Account is { NeedsSignIn: false }) _ = LoadRootAsync();
    }

    private void ShowAccount()
    {
        var a = Account;
        RemoveButton.IsEnabled = a != null;
        SignInAgainButton.IsEnabled = a is { Kind: M365AccessKind.User };
        AccountState.Text = a == null ? Loc.T("m365.noaccount")
            : a.NeedsSignIn ? Loc.T("m365.state.signin")
            : Loc.F(a.Kind == M365AccessKind.User ? "m365.state.user" : "m365.state.app", a.TenantId, a.ClientId)
              + (a.LastError != null ? " " + Loc.F("m365.state.error", a.LastError) : "");
    }

    private async Task LoadRootAsync()
    {
        var nodes = await BrowseAsync(null);
        if (nodes == null) return;
        Tree.ItemsSource = new ObservableCollection<M365NodeViewModel>(nodes.Select(n => new M365NodeViewModel(n, LoadChildrenAsync)));
        // The person's own OneDrive first, open.
        if (Tree.Items.Count > 0 && Tree.Items[0] is M365NodeViewModel first) first.IsExpanded = true;
    }

    private async Task LoadChildrenAsync(M365NodeViewModel parent)
    {
        var nodes = await BrowseAsync(parent.Node);
        parent.Show((nodes ?? []).Select(n => new M365NodeViewModel(n, LoadChildrenAsync)),
            nodes == null ? null : Loc.T(parent.Node.Kind == M365NodeKind.Group ? "m365.nothing" : "m365.nofolders"));
    }

    private async Task<List<M365Node>?> BrowseAsync(M365Node? node)
    {
        if (Account is not { } a) return null;
        BrowseError.Visibility = Visibility.Collapsed;
        try
        {
            var result = await PipeClient.CallAsync<M365BrowseResult>(Commands.M365Browse, new M365BrowseRequest
            {
                AccountId = a.Id,
                Node = node,
                Search = SearchBox.Text,
            }, TimeSpan.FromMinutes(2));
            if (result is { Ok: true }) return result.Items;
            ShowBrowseError(result?.Message ?? "");
        }
        catch (Exception e)
        {
            ShowBrowseError(Ui.Describe(e));
        }
        return null;
    }

    private void ShowBrowseError(string message)
    {
        BrowseError.Text = message;
        BrowseError.Visibility = Visibility.Visible;
        // The service may have just found the account can no longer sign in.
        _ = RefreshStateAsync();
    }

    private async Task RefreshStateAsync()
    {
        var id = Account?.Id;
        try
        {
            await M365Session.RefreshAsync();
        }
        catch (Exception)
        {
            return;
        }
        if (id != null && M365Session.Accounts.FirstOrDefault(x => x.Id == id) is { NeedsSignIn: true } && AccountBox.SelectedItem is M365AccountRow row)
        {
            row.Account.NeedsSignIn = true;
            ShowAccount();
        }
    }

    /// <summary>Searching opens the sites (or the users' OneDrive) with the words typed.</summary>
    private void Search_Click(object sender, RoutedEventArgs e)
    {
        if (Tree.ItemsSource is not IEnumerable<M365NodeViewModel> roots) return;
        var userDrives = roots.FirstOrDefault(r => r.Node.Id == M365Groups.UserDrives);
        var sites = roots.FirstOrDefault(r => r.Node.Id == M365Groups.Sites);
        // An address with @ is a person: their OneDrive, when the account can see others' (app-only).
        var target = userDrives != null && SearchBox.Text.Contains('@') ? userDrives : sites;
        target?.Reload();
    }

    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search_Click(sender, e);
    }

    private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        Choose((e.NewValue as M365NodeViewModel)?.Node is { Kind: M365NodeKind.Drive or M365NodeKind.Folder } n ? n : null);

    private void Choose(M365Node? node)
    {
        Choice = node;
        OkButton.IsEnabled = node != null;
        Chosen.Text = node == null ? Loc.T("m365.choose")
            : new M365Location(node.DriveId ?? node.Id, node.Path ?? "").Describe(node.DriveName);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Choice == null || Account == null) return;
        if (_isDestination && Account.ReadOnly)
        {
            Ui.Error(this, Loc.F("err.m365.readonly", Account.Label));
            return;
        }
        AccountId = Account.Id;
        DialogResult = true;
    }

    private void ShowAdd_Click(object sender, RoutedEventArgs e) => AddPanel.Visibility = Visibility.Visible;

    private void HideAdd_Click(object sender, RoutedEventArgs e) => AddPanel.Visibility = Visibility.Collapsed;

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (CertPanel == null) return;
        CertPanel.Visibility = AppMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Content = Loc.T(AppMode.IsChecked == true ? "m365.addapp" : "m365.signin");
    }

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        var tenant = TenantBox.Text.Trim();
        var client = ClientBox.Text.Trim();
        if (tenant.Length == 0 || client.Length == 0)
        {
            AddResult.Text = Loc.T("err.m365.app");
            return;
        }
        UserSettings.Current.M365TenantId = tenant;
        UserSettings.Current.M365ClientId = client;
        UserSettings.Save();
        if (AppMode.IsChecked == true)
            await SaveAsync(new M365SaveRequest
            {
                Account = new M365Account { Kind = M365AccessKind.App, TenantId = tenant, ClientId = client, CertificateThumbprint = ThumbprintBox.Text, ReadOnly = ReadOnlyBox.IsChecked == true },
            }, AddButton);
        else
            await SignInAsync(tenant, client, ReadOnlyBox.IsChecked == true, null, AddButton);
    }

    private async void SignInAgain_Click(object sender, RoutedEventArgs e)
    {
        if (Account is { Kind: M365AccessKind.User } a) await SignInAsync(a.TenantId, a.ClientId, a.ReadOnly, a.UserName, (Button)sender);
    }

    private async Task SignInAsync(string tenant, string client, bool readOnly, string? loginHint, Button button)
    {
        AddResult.Text = AccountState.Text = Loc.T("m365.signingin");
        _signIn?.Cancel();
        _signIn = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        M365SaveRequest request;
        button.IsEnabled = false;
        try
        {
            request = await M365Session.SignInAsync(this, tenant, client, readOnly, loginHint, _signIn.Token);
        }
        catch (Exception ex) when (ex is MsalException or OperationCanceledException or ArgumentException)
        {
            AddResult.Text = AccountState.Text = ex is OperationCanceledException or MsalClientException { ErrorCode: MsalError.AuthenticationCanceledError }
                ? Loc.T("m365.signin.cancelled")
                : Loc.F("m365.signin.failed", ex.Message);
            return;
        }
        finally
        {
            button.IsEnabled = true;
        }
        await SaveAsync(request, button);
    }

    private async Task SaveAsync(M365SaveRequest request, Button button)
    {
        button.IsEnabled = false;
        AddResult.Text = Loc.T("m365.checking");
        try
        {
            var saved = await PipeClient.CallAsync<M365Account>(Commands.M365Save, request, TimeSpan.FromMinutes(1));
            AddResult.Text = "";
            AddPanel.Visibility = Visibility.Collapsed;
            await LoadAccountsAsync(saved?.Id);
        }
        catch (Exception ex)
        {
            AddResult.Text = AccountState.Text = Ui.Describe(ex);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Account is not { } a || !Ui.Confirm(this, Loc.F("m365.remove.confirm", a.Label), danger: true)) return;
        try
        {
            await PipeClient.CallAsync(Commands.M365Delete, new M365AccountRequest { Id = a.Id });
            await LoadAccountsAsync(null);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }
}
