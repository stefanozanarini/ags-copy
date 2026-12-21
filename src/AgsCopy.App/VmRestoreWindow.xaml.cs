using System.Diagnostics;
using System.Windows;
using AgsCopy.Core.Ipc;

namespace AgsCopy.App;

/// <summary>
/// Single files from a backup of an Azure VM: a point is mounted read-only by the service, its volumes get
/// drive letters, and the files are taken from them in Explorer. Dismounted on request or when the window closes.
/// </summary>
public partial class VmRestoreWindow : Window
{
    public sealed record PointRow(VmPointInfo Point)
    {
        public string When => Point.Utc.ToLocalTime().ToString("g");
        public string Kind => Loc.T("vmrestore.kind." + Point.Kind);
        public string Changed => Fmt.Bytes(Point.BytesChanged);
        public string Week => Point.Week;
    }

    private readonly Guid _jobId;
    private VmMountResult? _mounted;

    public VmRestoreWindow(Guid jobId, string jobName)
    {
        InitializeComponent();
        _jobId = jobId;
        Title = Loc.F("vmrestore.title", jobName);
        Heading.Text = jobName;
        Loaded += async (_, _) => await LoadAsync();
        Closing += async (_, _) =>
        {
            if (_mounted != null) await UnmountAsync();
        };
    }

    private async Task LoadAsync()
    {
        try
        {
            var r = await PipeClient.CallAsync<VmPointsResponse>(Commands.VmPoints, new IdRequest { Id = _jobId }, TimeSpan.FromMinutes(1)) ?? new VmPointsResponse();
            PointGrid.ItemsSource = r.Points.Select(p => new PointRow(p)).ToList();
            if (PointGrid.Items.Count > 0) PointGrid.SelectedIndex = 0;
            Show(r.Mounted);
            if (r.Points.Count == 0) StateText.Text = Loc.T("err.vm.nopoints");
        }
        catch (Exception e)
        {
            StateText.Text = Ui.Describe(e);
        }
    }

    private void Show(VmMountResult? mounted)
    {
        _mounted = mounted;
        OpenButton.IsEnabled = UnmountButton.IsEnabled = mounted is { Drives.Count: > 0 } || mounted != null;
        StateText.Text = mounted == null ? "" : Loc.F("vmrestore.mountedat", mounted.Utc.ToLocalTime().ToString("g")) + " " + mounted.Message;
    }

    private async void Mount_Click(object sender, RoutedEventArgs e)
    {
        if (PointGrid.SelectedItem is not PointRow row) return;
        MountButton.IsEnabled = false;
        StateText.Text = Loc.T("vmrestore.mounting");
        try
        {
            Show(await PipeClient.CallAsync<VmMountResult>(Commands.VmMount, new VmMountRequest { Id = _jobId, Utc = row.Point.Utc }, TimeSpan.FromMinutes(10)));
        }
        catch (Exception ex)
        {
            StateText.Text = Ui.Describe(ex);
        }
        finally
        {
            MountButton.IsEnabled = true;
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        foreach (var drive in _mounted?.Drives ?? []) Process.Start(new ProcessStartInfo("explorer.exe", drive) { UseShellExecute = true });
    }

    private async void Unmount_Click(object sender, RoutedEventArgs e) => await UnmountAsync();

    private async Task UnmountAsync()
    {
        try
        {
            await PipeClient.CallAsync(Commands.VmUnmount, new IdRequest { Id = _jobId }, TimeSpan.FromMinutes(2));
            Show(null);
        }
        catch (Exception ex)
        {
            StateText.Text = Ui.Describe(ex);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
