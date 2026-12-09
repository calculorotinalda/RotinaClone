using System;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using RotinaClone.App.Helpers;
using RotinaClone.App.ViewModels;

namespace RotinaClone.App.Views
{
    public partial class MainWindow : Window
    {
        private const double DesignMinWidth = 1040.0;
        private const double DesignMinHeight = 660.0;
        private readonly bool _isWinPe;

        public MainWindow()
        {
            InitializeComponent();
            _isWinPe = ResolutionHelper.IsWinPeEnvironment();
            DataContext = new MainViewModel();

            Loaded += MainWindow_Loaded;
            SizeChanged += MainWindow_SizeChanged;
            StateChanged += MainWindow_StateChanged;
            Closed += MainWindow_Closed;
            SystemEvents.DisplaySettingsChanged += SystemEvents_DisplaySettingsChanged;

            if (_isWinPe)
            {
                WindowStyle = WindowStyle.None;
                WindowStartupLocation = WindowStartupLocation.Manual;
            }
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            AdaptWindowToScreen(initialLoad: true);
        }

        private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateResponsiveScale();
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (RootContainer != null)
            {
                bool isMax = WindowState == WindowState.Maximized || _isWinPe;
                RootContainer.CornerRadius = isMax ? new CornerRadius(0) : new CornerRadius(12);
                RootContainer.BorderThickness = isMax ? new Thickness(0) : new Thickness(1.5);
            }
            UpdateResponsiveScale();
        }

        private void SystemEvents_DisplaySettingsChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => AdaptWindowToScreen(initialLoad: false)));
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            SystemEvents.DisplaySettingsChanged -= SystemEvents_DisplaySettingsChanged;
        }

        private void AdaptWindowToScreen(bool initialLoad)
        {
            var workArea = SystemParameters.WorkArea;
            double screenW = workArea.Width > 0 ? workArea.Width : SystemParameters.PrimaryScreenWidth;
            double screenH = workArea.Height > 0 ? workArea.Height : SystemParameters.PrimaryScreenHeight;

            if (_isWinPe)
            {
                // Under WinPE / Ventoy, fill the entire monitor edge-to-edge regardless of resolution (800x600 up to 4K)
                Left = 0;
                Top = 0;
                Width = SystemParameters.PrimaryScreenWidth;
                Height = SystemParameters.PrimaryScreenHeight;
                WindowState = WindowState.Maximized;
                RootContainer.CornerRadius = new CornerRadius(0);
                RootContainer.BorderThickness = new Thickness(0);
            }
            else if (initialLoad)
            {
                // On regular Windows, clamp window safely inside the visible monitor work area
                double targetW = Math.Min(1120.0, screenW * 0.94);
                double targetH = Math.Min(720.0, screenH * 0.92);
                Width = Math.Max(640.0, targetW);
                Height = Math.Max(460.0, targetH);
                Left = workArea.Left + Math.Max(0, (screenW - Width) / 2.0);
                Top = workArea.Top + Math.Max(0, (screenH - Height) / 2.0);
            }

            UpdateResponsiveScale();
        }

        private void UpdateResponsiveScale()
        {
            if (RootScaleTransform == null) return;

            double availW = ActualWidth > 0 ? ActualWidth : Width;
            double availH = ActualHeight > 0 ? ActualHeight : Height;
            if (availW <= 0 || availH <= 0) return;

            // Automatically scale UI down smoothly on small resolutions (e.g. 800x600 or 1024x768 under Ventoy/CSM)
            // so zero buttons, logs, or sidebar elements ever get clipped; stay 1:1 native on >= 1040x660 monitors.
            if (availW < DesignMinWidth || availH < DesignMinHeight)
            {
                double scaleX = availW / DesignMinWidth;
                double scaleY = availH / DesignMinHeight;
                double scale = Math.Clamp(Math.Min(scaleX, scaleY), 0.55, 1.0);
                RootScaleTransform.ScaleX = scale;
                RootScaleTransform.ScaleY = scale;
            }
            else
            {
                RootScaleTransform.ScaleX = 1.0;
                RootScaleTransform.ScaleY = 1.0;
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                if (e.ClickCount == 2)
                {
                    MaximizeButton_Click(sender, e);
                }
                else
                {
                    DragMove();
                }
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Normal ? WindowState.Maximized : WindowState.Normal;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
