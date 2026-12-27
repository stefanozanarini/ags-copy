using System.IO;
using System.Windows;
using AgsCopy.Core.Ipc;
using Microsoft.Win32;

namespace AgsCopy.App;

/// <summary>A job of the export list, or of a file being imported.</summary>
public sealed class TransferRow
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string Paths { get; init; } = "";
    public string Scripts { get; init; } = "";
    public string ToDo { get; set; } = "";
    public bool Selected { get; set; } = true;
    public bool Selectable { get; init; } = true;
    public bool HasScripts => Scripts.Length > 0;
    public bool HasToDo => ToDo.Length > 0;
}

/// <summary>
/// Export: the jobs to write to an .agscopy file, with or without their passwords (sealed with a password of the
/// file). Import: what a file holds, its scripts shown before anything is added; the jobs come in switched off.
/// </summary>
public partial class TransferWindow : Window
{
    private const string Filter = "AGS-Copy (*.agscopy)|*.agscopy|JSON (*.json)|*.json|*.*|*.*";
    private readonly bool _import;
    private readonly string? _content;
    private readonly JobImportResponse? _preview;

    /// <summary>Jobs were imported: the list should be read again.</summary>
    public bool Imported { get; private set; }

    private TransferWindow(bool import, string? content = null, JobImportResponse? preview = null)
    {
        InitializeComponent();
        _import = import;
        _content = content;
        _preview = preview;
        Title = Loc.T(import ? "transfer.import.title" : "transfer.export.title");
        Heading.Text = Title;
        GoButton.Content = Loc.T(import ? "transfer.import.go" : "transfer.export.go");
        PasswordsBox.Content = Loc.T(import ? "transfer.import.passwords" : "transfer.export.passwords");
        PasswordsHint.Text = Loc.T(import ? "transfer.import.passwords.hint" : "transfer.export.passwords.hint");
        ConfirmLabel.Visibility = FileConfirm.Visibility = import ? Visibility.Collapsed : Visibility.Visible;
        Passwords_Changed(this, new RoutedEventArgs());
    }

    /// <summary>Export: the jobs of the list, the selected one ticked (all when none is).</summary>
    public static void Export(Window owner, IEnumerable<(Guid Id, string Name, string Source, string Destination)> jobs, Guid? selected)
    {
        var w = new TransferWindow(false) { Owner = owner };
        w.Hint.Text = Loc.T("transfer.export.hint");
        w.Jobs.ItemsSource = jobs.Select(j => new TransferRow
        {
            Id = j.Id,
            Name = j.Name,
            Paths = j.Source + "  →  " + j.Destination,
            Selected = selected == null || selected == j.Id,
        }).ToList();
        w.ShowDialog();
    }

    /// <summary>Import: picks a file, shows what it holds, and imports it if the user says so. True when jobs were added.</summary>
    public static async Task<bool> ImportAsync(Window owner)
    {
        var dialog = new OpenFileDialog { Title = Loc.T("transfer.import.title"), Filter = Filter };
        if (dialog.ShowDialog(owner) != true) return false;
        string content;
        JobImportResponse preview;
        try
        {
            content = await File.ReadAllTextAsync(dialog.FileName);
            preview = await PipeClient.CallAsync<JobImportResponse>(Commands.ImportJobs, new JobImportRequest { Content = content, Preview = true })
                ?? throw new InvalidOperationException("No answer.");
        }
        catch (Exception e)
        {
            Ui.Error(owner, e);
            return false;
        }
        var w = new TransferWindow(true, content, preview) { Owner = owner };
        w.Hint.Text = Loc.F("transfer.import.hint", preview.Computer ?? "?", preview.ExportedUtc.ToLocalTime().ToString("g", Loc.Culture));
        w.Jobs.ItemsSource = preview.Jobs.Select(Row).ToList();
        w.PasswordsBox.IsChecked = preview.HasPasswords;
        w.PasswordsBox.IsEnabled = preview.HasPasswords;
        if (!preview.HasPasswords) w.PasswordsHint.Text = Loc.T("transfer.import.nopasswords");
        w.Passwords_Changed(w, new RoutedEventArgs());
        w.ShowDialog();
        return w.Imported;
    }

    private static TransferRow Row(JobImportItem j) => new()
    {
        Id = j.Id,
        Name = j.Name,
        Paths = j.Source + "  →  " + j.Destination,
        Scripts = string.Join(Environment.NewLine, new[]
        {
            j.ScriptBefore == null ? null : Loc.F("transfer.script.before", j.ScriptBefore),
            j.ScriptAfter == null ? null : Loc.F("transfer.script.after", j.ScriptAfter),
        }.OfType<string>()),
        ToDo = string.Join(Environment.NewLine, j.ToDo.Select(t => "• " + t)),
        Selectable = false,
    };

    private void Passwords_Changed(object sender, RoutedEventArgs e)
    {
        if (PasswordGrid == null) return;
        PasswordGrid.IsEnabled = PasswordsBox.IsChecked == true;
    }

    private async void Go_Click(object sender, RoutedEventArgs e)
    {
        GoButton.IsEnabled = false;
        try
        {
            if (_import) await ImportAsync();
            else await ExportAsync();
        }
        catch (Exception ex)
        {
            Ui.Error(this, ex);
        }
        finally
        {
            GoButton.IsEnabled = true;
        }
    }

    private async Task ExportAsync()
    {
        var ids = (Jobs.ItemsSource as IEnumerable<TransferRow> ?? []).Where(r => r.Selected).Select(r => r.Id).ToList();
        if (ids.Count == 0)
        {
            Ui.Error(this, Loc.T("transfer.export.none"));
            return;
        }
        var withPasswords = PasswordsBox.IsChecked == true;
        if (withPasswords && FilePassword.Password != FileConfirm.Password)
        {
            Ui.Error(this, Loc.T("err.encrypt.mismatch"));
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = Title,
            Filter = Filter,
            FileName = $"AGS-Copy-{Environment.MachineName}-{DateTime.Now:yyyyMMdd}.agscopy",
        };
        if (dialog.ShowDialog(this) != true) return;
        var result = await PipeClient.CallAsync<JobExportResponse>(Commands.ExportJobs, new JobExportRequest
        {
            Ids = ids,
            IncludePasswords = withPasswords,
            FilePassword = withPasswords ? FilePassword.Password : null,
        }) ?? throw new InvalidOperationException("No answer.");
        await File.WriteAllTextAsync(dialog.FileName, result.Content);
        MessageBox.Show(this, Loc.F(withPasswords ? "transfer.export.done.passwords" : "transfer.export.done", result.Jobs, dialog.FileName),
            "AGS-Copy", MessageBoxButton.OK, MessageBoxImage.Information);
        DialogResult = true;
    }

    private async Task ImportAsync()
    {
        var withPasswords = PasswordsBox.IsChecked == true && _preview!.HasPasswords;
        if (withPasswords && FilePassword.Password.Length == 0)
        {
            Ui.Error(this, Loc.T("transfer.import.typepassword"));
            return;
        }
        if (_preview!.Jobs.Any(j => j.ScriptBefore != null || j.ScriptAfter != null) && !Ui.Confirm(this, Loc.T("transfer.import.scripts.confirm"), danger: true))
            return;
        var result = await PipeClient.CallAsync<JobImportResponse>(Commands.ImportJobs, new JobImportRequest
        {
            Content = _content!,
            FilePassword = withPasswords ? FilePassword.Password : null,
        }, TimeSpan.FromMinutes(2)) ?? throw new InvalidOperationException("No answer.");
        Imported = true;
        // What is left to do on each job, now that they are here.
        Jobs.ItemsSource = result.Jobs.Select(Row).ToList();
        GoButton.Visibility = Visibility.Collapsed;
        PasswordsBox.IsEnabled = PasswordGrid.IsEnabled = false;
        Hint.Text = Loc.F(result.Jobs.Any(j => j.ToDo.Count > 0) ? "transfer.import.done.todo" : "transfer.import.done", result.Jobs.Count);
    }
}
