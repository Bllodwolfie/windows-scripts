using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using ScriptSuite.Models;
using System.Windows.Controls;
using ScriptSuite.Services;
using ScriptSuite.ViewModels;

namespace ScriptSuite;

public partial class MainWindow : Window
{
    private readonly ManifestCatalog _catalog;
    private readonly DashboardStateStore _stateStore;
    private readonly ScheduleStore _scheduleStore;
    private readonly RiskConsentStore _riskStore;
    private readonly ScriptExecutor _executor;
    private readonly ScriptConfigService _configService;
    private readonly RunHistoryStore _historyStore;
    private readonly MainWindowViewModel _vm;

    public MainWindow(ManifestCatalog catalog, DashboardStateStore stateStore, ScheduleStore scheduleStore, RiskConsentStore riskStore, ScriptExecutor executor, ScriptConfigService configService, RunHistoryStore historyStore)
    {
        InitializeComponent();
        _catalog = catalog;
        _stateStore = stateStore;
        _scheduleStore = scheduleStore;
        _riskStore = riskStore;
        _executor = executor;
        _configService = configService;
        _historyStore = historyStore;

        _vm = new MainWindowViewModel(catalog, stateStore, scheduleStore, historyStore);
        DataContext = _vm;
        var history = new HistoryWindow(historyStore, catalog);
        history.CloseRequested += () => Workspace.SelectedItem = DashboardTab;
        HistoryTab.Content = history;
        var schedules = new ScheduledTasksWindow(catalog, scheduleStore, historyStore);
        schedules.ConfigureRequested += OpenSchedule;
        schedules.CloseRequested += () => Workspace.SelectedItem = DashboardTab;
        SchedulesTab.Content = schedules;
        RefreshView();

        UpdateThemeToggleIcon();
    }

    private void RefreshView()
    {
        _vm.Refresh();
    }

    private void HideButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning)
            return;
        if ((sender as FrameworkElement)?.DataContext is ScriptRowViewModel row)
        {
            row.IsHidden = true;
            RefreshView();
        }
    }

    private void ShowButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ScriptRowViewModel row)
        {
            row.IsHidden = false;
            RefreshView();
        }
    }

    private void RunAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRunning)
            return;
        var order = _catalog.BatchOrder(id => _stateStore.IsRunAllEnabled(id) && !_stateStore.IsHidden(id));
        if (order.Count == 0)
            return;

        OpenRunTab("Run All", new RunAllPreviewWindow(_executor, order, _historyStore));
    }

    private void ScheduleButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ScriptRowViewModel row)
            OpenSchedule(row.Manifest);
    }

    private void OpenSchedule(ScriptManifest manifest) =>
        OpenTask("Schedule: " + manifest.DisplayName, () => new ScheduleWindow(manifest, _scheduleStore, _riskStore, _catalog));

    private void RunButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsRunning && (sender as FrameworkElement)?.DataContext is ScriptRowViewModel row)
            OpenScriptRun(row.Manifest);
    }

    internal void OpenScriptRun(ScriptManifest manifest, RunJournal? journal = null) =>
        OpenRunTab((journal is null ? "Run: " : "Resume: ") + manifest.DisplayName,
            new ScriptRunWindow(manifest, _executor, _historyStore, journal));

    private void OpenRunTab(string title, WorkspacePage page)
    {
        _vm.IsRunning = true;
        SetSettingsEnabled(false);
        OpenTask(title, () => page, () =>
        {
            _vm.IsRunning = false;
            SetSettingsEnabled(true);
        });
    }

    private void SetSettingsEnabled(bool enabled)
    {
        foreach (TabItem tab in Workspace.Items)
            if (tab.Content is SettingsWindow settings)
            {
                settings.FlushEdits();
                tab.IsEnabled = enabled;
            }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsRunning && (sender as FrameworkElement)?.DataContext is ScriptRowViewModel row)
            OpenTask("Settings: " + row.Manifest.DisplayName, () => new SettingsWindow(row.Manifest, _configService));
    }

    private void OpenTask(string title, Func<WorkspacePage> create, Action? afterClose = null)
    {
        foreach (TabItem existing in Workspace.Items)
            if (Equals(existing.Header, title))
            {
                Workspace.SelectedItem = existing;
                existing.Focus();
                return;
            }

        var previous = (TabItem)Workspace.SelectedItem;
        var page = create();
        var tab = new TabItem { Header = title, Content = page };
        page.CloseRequested += () =>
        {
            page.FlushEdits();
            Workspace.SelectedItem = Workspace.Items.Contains(previous) && previous.IsEnabled ? previous : DashboardTab;
            Workspace.Items.Remove(tab);
            afterClose?.Invoke();
            RefreshView();
        };
        Workspace.Items.Add(tab);
        Workspace.SelectedItem = tab;
        tab.Focus();
    }

    internal void OpenSetup(Action finished)
    {
        DashboardTab.IsEnabled = HistoryTab.IsEnabled = SchedulesTab.IsEnabled = false;
        OpenTask("Setup", () => new FirstRunWizardWindow(_catalog.All, _configService), () =>
        {
            DashboardTab.IsEnabled = HistoryTab.IsEnabled = SchedulesTab.IsEnabled = true;
            Workspace.SelectedItem = DashboardTab;
            finished();
        });
    }

    private void Workspace_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != sender || e.AddedItems.Count == 0) return;
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is TabItem { Content: WorkspacePage previous })
            previous.FlushEdits();
        if (e.AddedItems[0] is TabItem { Content: FrameworkElement page } && SystemParameters.ClientAreaAnimation)
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0.65, 1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        foreach (TabItem tab in Workspace.Items)
            if (tab.Content is WorkspacePage page)
            {
                page.FlushEdits();
                if (!page.CanClose)
                {
                    Workspace.SelectedItem = tab;
                    e.Cancel = true;
                }
            }
        base.OnClosing(e);
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.CurrentTheme == "Dark" ? "Latte" : "Dark";
        ThemeManager.Apply(next);
        UpdateThemeToggleIcon();
    }

    private void UpdateThemeToggleIcon()
    {
        // Moon = currently Dark (click → Latte), Sun = currently Latte (click → Dark)
        bool isDark = ThemeManager.CurrentTheme == "Dark";
        if (MoonIcon != null) MoonIcon.Visibility = isDark ? Visibility.Visible : Visibility.Collapsed;
        if (SunIcon != null) SunIcon.Visibility = isDark ? Visibility.Collapsed : Visibility.Visible;
        if (ThemeToggleButton != null)
            ThemeToggleButton.ToolTip = isDark ? "Switch to Latte theme" : "Switch to Dark theme";
    }

    private void DashboardHelpButton_Click(object sender, RoutedEventArgs e)
    {
        DashboardHelpPanel.Visibility = DashboardHelpPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }
}
