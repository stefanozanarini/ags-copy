using System.Windows;
using AgsCopy.Core.Ipc;

namespace AgsCopy.App;

/// <summary>
/// An Azure VM as a job source: the app account of the service's account store that reaches it, and where
/// it is (subscription, resource group, name).
/// </summary>
public partial class AzureVmWindow : Window
{
    public AzureVmWindow(string? accountId, string? path)
    {
        InitializeComponent();
        if (AzureVmLocation.TryParse(path) is { } vm)
        {
            SubscriptionBox.Text = vm.SubscriptionId;
            GroupBox.Text = vm.ResourceGroup;
            VmBox.Text = vm.VmName;
        }
        Loaded += async (_, _) => await LoadAccountsAsync(accountId);
    }

    public string? AccountId { get; private set; }
    public string? Path { get; private set; }

    /// <summary>Only app accounts: a backup of a VM runs at night, with nobody there to sign in.</summary>
    private async Task LoadAccountsAsync(string? select)
    {
        try
        {
            var apps = (await M365Session.RefreshAsync()).Where(a => a.Kind == M365AccessKind.App).OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
            AccountBox.ItemsSource = apps;
            AccountBox.SelectedItem = apps.FirstOrDefault(a => a.Id == select) ?? apps.FirstOrDefault();
        }
        catch (Exception e)
        {
            Ui.Error(this, Ui.Describe(e));
        }
    }

    /// <summary>Adding an app account is done where the Microsoft 365 accounts are: the same app registration serves both.</summary>
    private async void Accounts_Click(object sender, RoutedEventArgs e)
    {
        var current = (AccountBox.SelectedItem as M365Account)?.Id;
        new M365Window(current, false) { Owner = this }.ShowDialog();
        await LoadAccountsAsync(current);
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (AccountBox.SelectedItem is not M365Account account)
        {
            Ui.Error(this, Loc.T("val.azvm.account"));
            return;
        }
        var path = $"{PathUtil.AzureVmScheme}{SubscriptionBox.Text.Trim()}/{GroupBox.Text.Trim()}/{VmBox.Text.Trim()}";
        if (AzureVmLocation.TryParse(path) is not { } vm)
        {
            Ui.Error(this, Loc.T("azvm.invalid"));
            return;
        }
        AccountId = account.Id;
        Path = vm.ToString();
        DialogResult = true;
    }
}
