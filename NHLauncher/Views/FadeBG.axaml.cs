using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NHLauncher.ViewModels;
using System;
using System.Diagnostics;

namespace NHLauncher.Views;

public partial class FadeBG : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly FadeBGViewModel _model = new();
    private Window? _window;

    public FadeBG()
    {
        InitializeComponent();
        DataContext = _model;
        _timer.Tick += OnTimerTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window != null) _window.PropertyChanged += OnVisibilityChanged;
        PropertyChanged += OnVisibilityChanged;
        UpdatePlayback();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        PropertyChanged -= OnVisibilityChanged;
        if (_window != null) _window.PropertyChanged -= OnVisibilityChanged;
        _window = null;
        StopPlayback();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
            UpdatePlayback();
    }

    private void UpdatePlayback()
    {
        if (!IsVisible || _window is { IsVisible: false } || _window?.WindowState == WindowState.Minimized)
        {
            StopPlayback();
        }
        else if (!_timer.IsEnabled)
        {
            _timer.Start();
            OnTimerTick(this, EventArgs.Empty);
        }
    }

    private void StopPlayback()
    {
        _timer.Stop();
        _model.ReleaseFrames();
    }

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_timer.IsEnabled || !IsEffectivelyVisible) return;
        try
        {
            await _model.AdvanceAsync();
        }
        catch (Exception ex)
        {
            StopPlayback();
            Trace.TraceError($"背景动画加载失败：{ex}");
        }
    }
}
