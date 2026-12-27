using System.Windows;
using AgsCopy.Core.Ipc;

namespace AgsCopy.App;

/// <summary>A key of the list.</summary>
public sealed record ApiKeyRow(ApiKey Key)
{
    public string Name => Key.Name;
    public string Scope => Loc.T("api.scope." + Key.Scope);
    public string Prefix => Key.Prefix + "…";
    public string Created => Key.CreatedUtc.ToLocalTime().ToString("g", Loc.Culture);
    public string Used => Key.LastUsedUtc?.ToLocalTime().ToString("g", Loc.Culture) ?? Loc.T("api.never");
}

public sealed record ApiScopeChoice(ApiScope Scope, string Text);

/// <summary>
/// The HTTP API for other programs on this computer: on or off, its port, and its keys. A key is shown once, when
/// it is made; the service keeps only its hash.
/// </summary>
public partial class ApiWindow : Window
{
    public ApiWindow()
    {
        InitializeComponent();
        ScopeBox.ItemsSource = new[]
        {
            new ApiScopeChoice(ApiScope.Read, Loc.T("api.scope.Read")),
            new ApiScopeChoice(ApiScope.Run, Loc.T("api.scope.Run")),
        };
        ScopeBox.SelectedIndex = 0;
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync(ApiSettingsResponse? settings = null)
    {
        try
        {
            settings ??= await PipeClient.CallAsync<ApiSettingsResponse>(Commands.ApiSettings) ?? new();
            Show(settings);
        }
        catch (Exception e)
        {
            Ui.Error(this, e);
        }
    }

    private void Show(ApiSettingsResponse s)
    {
        EnabledBox.IsChecked = s.Enabled;
        PortBox.Text = s.Port.ToString();
        UrlBox.Text = s.Url;
        IsEnabled = true;
        if (!s.Available)
        {
            StateText.Text = Loc.T("api.portable");
            EnabledBox.IsEnabled = PortBox.IsEnabled = false;
        }
        else if (!s.Enabled) StateText.Text = Loc.T("api.off");
        else if (s.Error != null) StateText.Text = Loc.F("api.error", s.Error);
        else StateText.Text = Loc.T("api.on");
        StateText.Foreground = (System.Windows.Media.Brush)FindResource(s.Enabled && s.Error != null ? "Danger" : s.Enabled ? "Ok" : "Muted");
        KeysGrid.ItemsSource = s.Keys.Select(k => new ApiKeyRow(k)).ToList();
        HowTo.Text = Loc.F("api.howto.text", s.Url);
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), out var port))
        {
            Ui.Error(this, Loc.T("err.api.port"));
            return;
        }
        try
        {
            var s = await PipeClient.CallAsync<ApiSettingsResponse>(Commands.ApiSave, new ApiSaveRequest { Enabled = EnabledBox.IsChecked == true, Port = port });
            if (s != null) Show(s);
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var r = await PipeClient.CallAsync<ApiKeyCreateResponse>(Commands.ApiKeyCreate, new ApiKeyCreateRequest
            {
                Name = NameBox.Text.Trim(),
                Scope = ScopeBox.SelectedValue is ApiScope scope ? scope : ApiScope.Read,
            });
            if (r == null) return;
            NameBox.Text = "";
            SecretBox.Text = r.Secret;
            SecretPanel.Visibility = Visibility.Visible;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(SecretBox.Text);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // The clipboard is busy: the key can still be selected and copied by hand.
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (KeysGrid.SelectedItem is not ApiKeyRow row || !Ui.Confirm(this, Loc.F("api.delete.confirm", row.Name), danger: true)) return;
        try
        {
            await PipeClient.CallAsync(Commands.ApiKeyDelete, new ApiKeyRequest { Id = row.Key.Id });
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
    }
}
