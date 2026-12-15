using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using ScriptSuite.Models;
using ScriptSuite.Services;
using ScriptSuite.ViewModels;

namespace ScriptSuite;

public partial class RunAllPreviewWindow : WorkspacePage
{
    private readonly ScriptExecutor _executor;
    private readonly RunHistoryStore _history;
    private readonly IReadOnlyList<ScriptManifest> _order;
    private readonly ObservableCollection<RunScriptPreviewItem> _sections = new();
    private bool _running;
    internal override bool CanClose => !_running;
    private int _finalized;

    public RunAllPreviewWindow(ScriptExecutor executor, IReadOnlyList<ScriptManifest> order, RunHistoryStore history)
    {
        InitializeComponent();
        _executor = executor;
        _order = order;
        _history = history;
        SectionList.ItemsSource = _sections;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        foreach (var manifest in _order)
            _sections.Add(new RunScriptPreviewItem(manifest));

        // Populate the combined preview: each script's dry-run, run in-process
        // (never elevated). Runs off the UI thread so the window stays live.
        RunPreviewAsync();
    }

    private async void RunPreviewAsync()
    {
        await Task.Run(() =>
        {
            foreach (var section in _sections)
            {
                var manifest = section.Manifest;
                string configPath = AppPaths.ConfigPathFor(manifest.Id);

                if (!manifest.SupportsDryRun)
                {
                    SetUi(section, s => s.PreviewMessage =
                        "No preview — this script only generates a report and changes nothing.");
                    SetUi(section, _ => { _finalized++; UpdateSummary(); });
                    continue;
                }

                try
                {
                    var (items, result) = _executor.GetDryRunItems(manifest.Id, configPath);
                    foreach (var item in items)
                        SetUi(section, s => s.PreviewItems.Add(item));
                    foreach (var line in result.Logs)
                        SetUi(section, s => s.AddLog(line));

                    if (items.Count == 0 && result.Outcome == RunOutcome.Failed)
                    {
                        var error = result.Logs.FirstOrDefault(l => l.StartsWith("ERROR") || l.StartsWith("SCRIPT ERROR"));
                        SetUi(section, s => s.PreviewMessage = "Preview failed: " + (error ?? "unknown error"));
                    }
                    else if (items.Count == 0)
                    {
                        SetUi(section, s => s.PreviewMessage = "Nothing to do right now.");
                    }
                    // Collapse/expand per section: >20 items starts collapsed with summary.
                    SetUi(section, s => { s.FinalizePreview(); _finalized++; UpdateSummary(); });
                }
                catch (Exception ex)
                {
                    SetUi(section, s => s.PreviewMessage = "Preview failed: " + ex.Message);
                    SetUi(section, s => { s.FinalizePreview(); _finalized++; UpdateSummary(); });
                }
            }
        });
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        var trustStore = new ConfigTrustStore();
        foreach (var section in _sections)
        {
            if (!trustStore.IsTrusted(section.Manifest.Id))
            {
                if (!ConfigReviewDialog.EnsureTrusted(Window.GetWindow(this), section.Manifest, trustStore))
                    return;
            }
        }

        var binSelection = _sections.FirstOrDefault(s => s.Manifest.Id == "EmptyRecycleBin")?
            .PreviewItems.Where(i => i.Action == "Delete" && i.SelectionId != null)
            .Select(i => i.SelectionId!).ToArray();
        _running = true;
        CloseButton.IsEnabled = false;
        ConfirmButton.IsEnabled = false;
        await Task.Run(() =>
        {
            int total = _sections.Count;
            int index = 0;
            int success = 0, warned = 0, failed = 0, cancelled = 0;

            foreach (var section in _sections)
            {
                index++;
                var manifest = section.Manifest;
                string configPath = AppPaths.ConfigPathFor(manifest.Id);

                SetUi(section, s => s.Status = RunPhaseStatus.Running);
                SetUi(ProgressText, t => { t.Text = $"Running {manifest.DisplayName} ({index} of {total})…"; t.Visibility = Visibility.Visible; });

                ScriptRunResult result;
                var startedAt = DateTime.Now;
                try
                {
                    result = manifest.RequiresAdmin
                        ? _executor.RunElevated(manifest.Id, configPath)
                        : _executor.ExecuteInProcess(manifest.Id, configPath, dryRun: false,
                            includeOnly: manifest.Id == "EmptyRecycleBin" ? binSelection : null);
                }
                catch (Exception ex)
                {
                    result = new ScriptRunResult
                    {
                        Outcome = RunOutcome.Failed,
                        ScriptId = manifest.Id,
                        Logs = new List<string> { "Run error: " + ex.Message },
                    };
                }
                var finishedAt = DateTime.Now;

                // Milestone 10: every executed run - including Run All's per-
                // script legs - is recorded in run history, so the history list
                // is complete no matter how a run was launched.
                _history.Insert(manifest.Id, startedAt, finishedAt, result.Outcome, RunHistoryStore.BuildSummary(result.Logs));

                foreach (var line in result.Logs)
                    SetUi(section, s => s.AddLog(line));

                switch (result.Outcome)
                {
                    case RunOutcome.Success: success++; break;
                    case RunOutcome.Warning: warned++; break;
                    case RunOutcome.Cancelled: cancelled++; break;
                    default: failed++; break;
                }
                SetUi(section, s => s.Status = result.Outcome switch
                {
                    RunOutcome.Success => RunPhaseStatus.Success,
                    RunOutcome.Warning => RunPhaseStatus.Warning,
                    RunOutcome.Cancelled => RunPhaseStatus.Cancelled,
                    _ => RunPhaseStatus.Failed,
                });
            }

            SetUi(ProgressText, t =>
            {
                var parts = new List<string>();
                if (success > 0) parts.Add($"{success} succeeded");
                if (warned > 0) parts.Add($"{warned} with warnings");
                if (failed > 0) parts.Add($"{failed} failed");
                if (cancelled > 0) parts.Add($"{cancelled} cancelled");
                t.Text = parts.Count == 0 ? "Run All finished — nothing ran." : "Run All finished — " + string.Join(", ", parts) + ".";
                t.Visibility = Visibility.Visible;
            });
        });
        _running = false;
        CloseButton.IsEnabled = true;
    }

    /// <summary>Top-line aggregate across all sections, recomputed from the same
    /// PreviewItems already gathered (no re-scan). Counts the established
    /// DryRunItem verbs (Delete/Move/Skip); report-only scripts (no dry-run
    /// support) cannot contribute item counts and are tallied separately.</summary>
    public static string BuildSummaryText(int deleteCount, int moveCount, int skipCount, int reportOnlyCount, int finalizedCount, int totalCount)
    {
        var parts = new List<string>();
        if (deleteCount > 0) parts.Add($"{deleteCount:N0} to delete");
        if (moveCount > 0) parts.Add($"{moveCount:N0} to move");
        if (skipCount > 0) parts.Add($"{skipCount:N0} to skip");
        string suffix = reportOnlyCount > 0
            ? $" (+ {reportOnlyCount:N0} report-only script{(reportOnlyCount == 1 ? "" : "s")} — no preview)"
            : "";
        if (finalizedCount < totalCount)
            return parts.Count == 0 ? "Gathering previews…" : "Gathering previews so far: " + string.Join(", ", parts) + suffix + "…";
        if (parts.Count == 0 && reportOnlyCount == 0)
            return "Nothing to do right now.";
        if (parts.Count == 0)
            return "Nothing to do right now" + suffix + ".";
        return "Across all scripts: " + string.Join(", ", parts) + suffix + ".";
    }

    private void UpdateSummary()
    {
        int del = 0, mov = 0, skip = 0;
        foreach (var section in _sections)
        {
            foreach (var item in section.PreviewItems)
            {
                string action = (item.Action ?? "").ToLowerInvariant();
                if (action == "delete") del++;
                else if (action == "move") mov++;
                else if (action == "skip") skip++;
            }
        }
        int reportOnly = _sections.Count(s => !s.Manifest.SupportsDryRun);
        ConfirmButton.IsEnabled = _finalized == _sections.Count;
        SummaryText.Text = BuildSummaryText(del, mov, skip, reportOnly, _finalized, _sections.Count);
    }

    private void TogglePreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is RunScriptPreviewItem item)
            item.TogglePreview();
        else if (sender is System.Windows.Controls.Button btn2 && btn2.DataContext is RunScriptPreviewItem item2)
            item2.TogglePreview();
    }

    private void SetUi(RunScriptPreviewItem section, Action<RunScriptPreviewItem> action) =>
        Dispatcher.BeginInvoke(() => action(section));

    private void SetUi(System.Windows.Controls.TextBlock text, Action<System.Windows.Controls.TextBlock> action) =>
        Dispatcher.BeginInvoke(() => action(text));

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_running)
        {
            Close();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}