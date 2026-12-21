using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgsCopy.Core.Ipc;

namespace AgsCopy.App;

/// <summary>The service's accounts for Windows shares, by id, as last read from it.</summary>
public static class NetworkSession
{
    private static Dictionary<string, NetworkAccount> _accounts = [];

    public static IReadOnlyCollection<NetworkAccount> Accounts => _accounts.Values;

    public static IReadOnlyDictionary<string, string> Names => _accounts.ToDictionary(a => a.Key, a => a.Value.Label);

    public static string? Name(string? id) => id != null && _accounts.TryGetValue(id, out var a) ? a.Label : null;

    public static async Task<IReadOnlyCollection<NetworkAccount>> RefreshAsync()
    {
        var list = await PipeClient.CallAsync<List<NetworkAccount>>(Commands.NetAccounts) ?? [];
        _accounts = list.ToDictionary(a => a.Id);
        return Accounts;
    }
}

/// <summary>Row of the account list.</summary>
public sealed record NetworkAccountRow(NetworkAccount Account)
{
    public string Name => Account.Name.Length > 0 ? Account.Name : Account.UserName;
    public string UserName => Account.UserName;
    public string Used => Account.Jobs.Count == 0 ? Loc.T("net.used.none") : Loc.F("net.used", Account.Folders, string.Join(", ", Account.Jobs));
}

/// <summary>
/// Adds, changes and removes the accounts for Windows shares; opened from a source or destination it also
/// picks the one the folder uses. Passwords go to the service and never come back.
/// </summary>
public partial class NetworkAccountsWindow : Window
{
    private NetworkAccount? _editing;

    /// <summary>The account chosen with "Use this account".</summary>
    public string? Chosen { get; private set; }

    /// <param name="select">The account to show first.</param>
    /// <param name="choose">Opened from a folder: "Use this account" picks one for it.</param>
    public NetworkAccountsWindow(string? select, bool choose)
    {
        InitializeComponent();
        UseButton.Visibility = choose ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) => await LoadAsync(select);
    }

    private NetworkAccountRow? Selected => Grid.SelectedItem as NetworkAccountRow;

    private async Task LoadAsync(string? select)
    {
        try
        {
            var accounts = await NetworkSession.RefreshAsync();
            var rows = accounts.OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).Select(a => new NetworkAccountRow(a)).ToList();
            Grid.ItemsSource = rows;
            Grid.SelectedItem = rows.FirstOrDefault(r => r.Account.Id == select) ?? rows.FirstOrDefault();
            if (rows.Count == 0) Edit(null);
        }
        catch (Exception e)
        {
            Ui.Error(this, e);
        }
    }

    private void Grid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Selected is { } row) Edit(row.Account);
    }

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (UseButton.Visibility == Visibility.Visible && Selected != null) Use_Click(sender, e);
    }

    /// <summary>Shows an account in the form, or an empty form for a new one.</summary>
    private void Edit(NetworkAccount? a)
    {
        _editing = a;
        EditTitle.Text = a == null ? Loc.T("net.new.title") : Loc.F("net.edit.title", a.Label);
        NameBox.Text = a?.Name ?? "";
        UserBox.Text = a?.UserName ?? "";
        PasswordBox.Password = "";
        PasswordHint.Text = a == null ? "" : Loc.F("net.password.kept", a.ChangedUtc.ToLocalTime().ToString("g", Loc.Culture));
        TestButton.IsEnabled = DeleteButton.IsEnabled = a != null;
        Result.Text = "";
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        Grid.SelectedItem = null;
        Edit(null);
        UserBox.Focus();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Password;
        if (_editing != null && password.Length == 0 && !string.Equals(UserBox.Text.Trim(), _editing.UserName, StringComparison.OrdinalIgnoreCase))
        {
            Ui.Error(this, Loc.F("err.password", UserBox.Text.Trim()));
            return;
        }
        // A new password changes every job that uses the account: say which ones first.
        if (_editing is { Jobs.Count: > 0 } used && password.Length > 0
            && !Ui.Confirm(this, Loc.F("net.password.confirm", used.Label, string.Join(", ", used.Jobs))))
            return;
        SaveButton.IsEnabled = false;
        try
        {
            var saved = await PipeClient.CallAsync<NetworkAccount>(Commands.NetSave, new NetworkAccountSave
            {
                Account = new NetworkAccount { Id = _editing?.Id ?? "", Name = NameBox.Text.Trim(), UserName = UserBox.Text.Trim() },
                Password = password.Length > 0 ? password : null,
            });
            await LoadAsync(saved?.Id);
            Result.Foreground = (System.Windows.Media.Brush)FindResource("Ok");
            Result.Text = Loc.T("net.saved");
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is not { } a || !Ui.Confirm(this, Loc.F("net.delete.confirm", a.Label), danger: true)) return;
        try
        {
            await PipeClient.CallAsync(Commands.NetDelete, new NetworkAccountRequest { Id = a.Id });
            await LoadAsync(null);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    /// <summary>Connects every share whose folders use the account, with its stored password.</summary>
    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_editing is not { } a) return;
        TestButton.IsEnabled = false;
        Result.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        Result.Text = Loc.T("endpoint.testing");
        try
        {
            var test = await PipeClient.CallAsync<NetworkAccountTest>(Commands.NetTest, new NetworkAccountRequest { Id = a.Id }, TimeSpan.FromMinutes(2));
            var lines = test?.Lines ?? [];
            Result.Foreground = (System.Windows.Media.Brush)FindResource(lines.All(l => l.Ok || l.Share.Length == 0) ? "Ok" : "Danger");
            Result.Text = string.Join(Environment.NewLine, lines.Select(l => l.Share.Length == 0 ? l.Message : $"{(l.Ok ? "✓" : "✗")} {l.Share}: {l.Message}"));
        }
        catch (Exception ex)
        {
            Result.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
            Result.Text = Ui.Describe(ex);
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void Use_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
        {
            Ui.Error(this, Loc.T("net.choose"));
            return;
        }
        Chosen = row.Account.Id;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (UseButton.Visibility == Visibility.Visible) DialogResult = false;
        else Close();
    }
}
