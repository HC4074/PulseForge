using PulseForge.Models;
using PulseForge.Services;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace PulseForge;

public partial class MainWindow : Window
{
    private readonly StressEngine _engine = new();
    private StressFault? _lastFault;
    private readonly List<ScoreDisplay> _scores = [];

    public MainWindow()
    {
        InitializeComponent();
        var logical = Environment.ProcessorCount;
        WorkersSlider.Maximum = logical;
        WorkersSlider.Value = logical;
        var availableMiB = GetSafeMemoryMaximum();
        MemorySlider.Maximum = availableMiB;
        MemorySlider.Value = Math.Min(availableMiB, 4096);
        Avx512Item.IsEnabled = StressEngine.Avx512Available;
        ShaderRadio.IsEnabled = StressEngine.ShaderCompilerAvailable;
        CapabilityText.Text = $"{logical} LOGICAL PROCESSORS   •   AVX2 {(StressEngine.Avx2Available ? "READY" : "UNAVAILABLE")}   •   AVX-512 {(StressEngine.Avx512Available ? "READY" : "UNAVAILABLE")}   •   SHADER COMPILER {(StressEngine.ShaderCompilerAvailable ? "READY" : "UNAVAILABLE")}";
        _engine.Snapshot += snapshot => Dispatcher.BeginInvoke(() => ApplySnapshot(snapshot));
        _engine.Fault += fault => Dispatcher.BeginInvoke(() => ApplyFault(fault));
        _engine.PhaseCompleted += score => Dispatcher.BeginInvoke(() => ApplyScore(score));
        _engine.StateChanged += state => Dispatcher.BeginInvoke(() => ApplyState(state));
        var interrupted = RunJournal.ReadInterrupted();
        if (interrupted is not null)
        {
            DiagnosisPanel.Visibility = Visibility.Visible;
            DiagnosisTitle.Text = "PREVIOUS RUN INTERRUPTED";
            DiagnosisText.Text = $"The previous {interrupted.Profile} campaign ended without a clean result during {interrupted.Phase}. This is consistent with a reset, crash, power loss, or forced termination; it is not proof of hardware instability.";
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        _lastFault = null;
        _scores.Clear(); ScoreItems.ItemsSource = null; ScorePanel.Visibility = Visibility.Collapsed; CompositeText.Text = "—";
        DiagnosisPanel.Visibility = Visibility.Collapsed;
        RunProgress.Value = 0;
        var settings = ReadSettings();
        SetControlsEnabled(false);
        try { await _engine.RunAsync(settings); }
        catch (Exception ex)
        {
            ApplyFault(new StressFault(DateTimeOffset.Now, -1, "launch", 0, 0, 0, ex.Message));
            ApplyState(RunState.Failed);
        }
        finally { SetControlsEnabled(true); }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _engine.Stop();

    private StressSettings ReadSettings()
    {
        var profileRadio = FindVisualChildren<RadioButton>(this).First(r => r.IsChecked == true && r.Tag is not null);
        var profile = Enum.Parse<StressProfile>(profileRadio.Tag.ToString()!);
        var simd = Enum.Parse<SimdMode>(((ComboBoxItem)SimdCombo.SelectedItem).Tag.ToString()!);
        var minutes = int.Parse(((ComboBoxItem)DurationCombo.SelectedItem).Tag.ToString()!);
        var pulse = int.Parse(((ComboBoxItem)PulseCombo.SelectedItem).Tag.ToString()!);
        return new StressSettings(profile, simd, (int)WorkersSlider.Value, (int)MemorySlider.Value, 80,
            TimeSpan.FromMinutes(minutes), 0, pulse);
    }

    private void ApplySnapshot(EngineSnapshot snapshot)
    {
        TimeText.Text = snapshot.Elapsed.ToString(@"mm\:ss");
        PhaseLabel.Text = snapshot.Phase;
        RunProgress.Value = snapshot.Progress;
        CycleText.Text = snapshot.Cycle.ToString("00");
        VerifiedText.Text = FormatBytes(snapshot.VerifiedBytes);
        EngineText.Text = snapshot.SimdPath;
    }

    private void ApplyFault(StressFault fault)
    {
        _lastFault = fault;
        DiagnosisPanel.Visibility = Visibility.Visible;
        DiagnosisTitle.Text = $"MISMATCH — {fault.Kernel.ToUpperInvariant()}";
        DiagnosisText.Text = Diagnose(fault);
    }

    private void ApplyScore(PhaseScore score)
    {
        var suffix = score.Valid ? $"±{score.SpreadPercent:F1}%" : $"high variance {score.SpreadPercent:F1}%";
        _scores.Add(new ScoreDisplay(score.Phase, $"{score.RawScore:F2} {score.Unit}  ·  {score.PulseMark:F0} pts  ·  {suffix}", score.PulseMark, score.Valid));
        ScoreItems.ItemsSource = null; ScoreItems.ItemsSource = _scores.TakeLast(5).ToArray();
        ScorePanel.Visibility = Visibility.Visible;
        var valid = _scores.Where(x => x.Valid && x.Points > 0).ToArray();
        CompositeText.Text = valid.Length == 0 ? "INVALID" : Math.Exp(valid.Average(x => Math.Log(x.Points))).ToString("F0");
        if (!score.Valid && _lastFault is null)
        {
            DiagnosisPanel.Visibility = Visibility.Visible;
            DiagnosisTitle.Text = "INCONCLUSIVE — HIGH VARIANCE";
            DiagnosisText.Text = "This phase varied more than 5%. Repeated variance can accompany fabric/FCLK or clock instability, but background load, throttling, power limits, scheduling, and paging can produce the same signal. Close other applications and repeat before treating it as instability.";
        }
    }

    private void ApplyState(RunState state)
    {
        StateLabel.Text = state.ToString().ToUpperInvariant();
        switch (state)
        {
            case RunState.Running:
                StateLabel.Foreground = (Brush)FindResource("CyanBrush"); ResultText.Text = "IN PROGRESS";
                ResultText.Foreground = (Brush)FindResource("CyanBrush"); StopButton.IsEnabled = true; break;
            case RunState.Stopping:
                StateLabel.Text = "STOPPING"; StopButton.IsEnabled = false; break;
            case RunState.Passed:
                PhaseLabel.Text = "Campaign completed"; ResultText.Text = "PASS";
                ResultText.Foreground = (Brush)FindResource("CyanBrush"); StopButton.IsEnabled = false; break;
            case RunState.Failed:
                PhaseLabel.Text = "Instability detected"; StateLabel.Foreground = (Brush)FindResource("OrangeBrush");
                ResultText.Text = "FAIL"; ResultText.Foreground = (Brush)FindResource("OrangeBrush"); StopButton.IsEnabled = false; break;
            case RunState.Aborted:
                PhaseLabel.Text = "Campaign stopped"; ResultText.Text = "ABORTED";
                ResultText.Foreground = (Brush)FindResource("MutedBrush"); StopButton.IsEnabled = false; break;
        }
    }

    private static string Diagnose(StressFault fault)
    {
        var likely = fault.Kernel switch
        {
            "memory-weave" => "Most consistent with memory-controller, RAM timing, fabric/ring, or DIMM instability.",
            "address-inversion" => "Most consistent with RAM cells, timings, memory-controller, or fabric/ring instability.",
            "shader-forge" => "Most consistent with CPU core, cache/ring, or memory-controller instability under compilation-like work.",
            "vector" => "Most consistent with CPU core/vector execution, cache, voltage, or thermal instability.",
            "transient" => "Most consistent with voltage-frequency transition, per-core boost, or load-line instability.",
            "cache-relay" => "Most consistent with cache coherency, ring/interconnect, fabric, or core instability.",
            _ => "The test engine stopped unexpectedly. Review cooling, voltage, memory settings, and Windows hardware-error logs."
        };
        var evidence = fault.Worker >= 0 ? $" Worker {fault.Worker}, byte offset 0x{fault.Offset:X}." : string.Empty;
        return $"{likely}{evidence} Attribution is indicative, not proof of a physical component. {fault.Message}";
    }

    private void SetControlsEnabled(bool enabled)
    {
        StartButton.IsEnabled = enabled;
        foreach (var control in FindVisualChildren<Control>(this))
            if (control is Slider or ComboBox or RadioButton) control.IsEnabled = enabled && (control != Avx512Item || StressEngine.Avx512Available) && (control != ShaderRadio || StressEngine.ShaderCompilerAvailable);
        StopButton.IsEnabled = !enabled;
    }

    private static int GetSafeMemoryMaximum()
    {
        var info = GC.GetGCMemoryInfo();
        var totalMiB = info.TotalAvailableMemoryBytes / 1024 / 1024;
        return (int)Math.Clamp(totalMiB * 3 / 4, 512, 131072);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1L << 40) return $"{bytes / (double)(1L << 40):F2} TiB";
        if (bytes >= 1L << 30) return $"{bytes / (double)(1L << 30):F2} GiB";
        return $"{bytes / (double)(1L << 20):F0} MiB";
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    private void MemorySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (MemoryValue is not null) MemoryValue.Text = $"{(int)e.NewValue} MiB"; }
    private void WorkersSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) { if (WorkersValue is not null) WorkersValue.Text = ((int)e.NewValue).ToString(); }
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else if (WindowState == WindowState.Normal) DragMove();
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    protected override void OnClosing(CancelEventArgs e) { _engine.Stop(); _engine.Dispose(); base.OnClosing(e); }

    private sealed record ScoreDisplay(string Phase, string Display, double Points, bool Valid);
}
