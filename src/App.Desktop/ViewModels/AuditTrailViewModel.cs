using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LINKK.Application.Audit;

namespace LINKK.Desktop.ViewModels;

/// <summary>
/// ViewModel for the "Journal d'audit" page (Pilotage group).
/// Displays the audit event chain, chain-integrity status, and provides
/// CSV / JSON / signed-JSON export actions.
/// </summary>
public sealed partial class AuditTrailViewModel : ViewModelBase
{
    private readonly IAuditTrail _audit;

    /// <summary>
    /// Callback wired by the view to invoke Avalonia's StorageProvider
    /// (SaveFilePickerAsync) without importing Avalonia from the VM.
    /// Receives (suggestedName, content) and handles the OS dialog + write.
    /// </summary>
    public Func<string, byte[], Task>? SaveFileCallback { get; set; }

    public AuditTrailViewModel(IAuditTrail audit) => _audit = audit;

    public ObservableCollection<AuditEventRow> Events { get; } = [];

    [ObservableProperty] private string _chainStatus = "—";
    [ObservableProperty] private bool _chainIntact;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _filterText = "";

    private readonly List<AuditEventRow> _allEvents = [];

    partial void OnFilterTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var query = (FilterText ?? "").Trim();
        Events.Clear();
        foreach (var row in _allEvents)
        {
            if (query.Length == 0
                || row.Type.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Outcome.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                Events.Add(row);
            }
        }
    }

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var rows = await _audit.QueryAsync(new AuditQuery { Take = 500 }, default).ConfigureAwait(true);
            _allEvents.Clear();
            foreach (var e in rows)
                _allEvents.Add(new AuditEventRow(e.Seq, e.Timestamp, e.Type.ToString(), e.Outcome.ToString(), e.Message));
            ApplyFilter();
            await VerifyAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
            ToastBus.Show("Échec du chargement du journal d'audit.", ToastType.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private async Task VerifyAsync()
    {
        try
        {
            var v = await _audit.VerifyAsync(default).ConfigureAwait(true);
            ChainIntact = v.Intact;
            ChainStatus = v.Intact
                ? $"Chaîne intègre ({v.Count} événements)"
                : $"Altération détectée au #{v.FirstBrokenSeq}";
        }
        catch (Exception)
        {
            ToastBus.Show("Échec de la vérification d'intégrité.", ToastType.Error);
        }
    }

    [RelayCommand]
    private Task ExportCsvAsync() => ExportAsync(ExportFormat.Csv, signed: false);

    [RelayCommand]
    private Task ExportJsonAsync() => ExportAsync(ExportFormat.Json, signed: false);

    [RelayCommand]
    private Task ExportSignedAsync() => ExportAsync(ExportFormat.Json, signed: true);

    private async Task ExportAsync(ExportFormat fmt, bool signed)
    {
        try
        {
            var export = await _audit.ExportAsync(new AuditQuery { Take = int.MaxValue }, fmt, signed, default)
                .ConfigureAwait(true);

            if (signed && !export.Signed)
                ToastBus.Show("Broker injoignable — export non signé.", ToastType.Warning);

            if (SaveFileCallback is { } save)
                await save(export.SuggestedFileName, export.Content).ConfigureAwait(true);
            else
                ToastBus.Show("Impossible d'ouvrir la boîte de dialogue de sauvegarde.", ToastType.Error);
        }
        catch (Exception)
        {
            ToastBus.Show("Échec de l'export du journal d'audit.", ToastType.Error);
        }
    }
}

public sealed record AuditEventRow(long Seq, DateTimeOffset Timestamp, string Type, string Outcome, string Message);
