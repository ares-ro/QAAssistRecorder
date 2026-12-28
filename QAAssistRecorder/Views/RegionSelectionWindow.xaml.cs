using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using QAAssistRecorder.Interop;
using ScreenRecorderLib;

namespace QAAssistRecorder.Views;

public partial class RegionSelectionWindow : Window
{
    private readonly CaptureDisplay display;
    private readonly RegionSelectionWindow dialog;
    private Point startPoint;
    private (CaptureDisplay Display, ScreenRect Bounds)? selection;

    private RegionSelectionWindow(CaptureDisplay display, RegionSelectionWindow? dialog = null)
    {
        this.display = display;
        this.dialog = dialog ?? this;
        InitializeComponent();
    }

    internal static (CaptureDisplay Display, ScreenRect Bounds)? SelectRegion(Window owner)
    {
        var displays = CaptureTargets.GetDisplays();
        if (displays.Count == 0) return null;

        var dialog = new RegionSelectionWindow(displays[0]) { Owner = owner };
        // 모달 창이 열린 뒤 보조 창을 띄워 모든 화면에서 입력을 받습니다.
        dialog.Loaded += (_, _) =>
        {
            foreach (var display in displays.Skip(1))
            {
                var overlay = new RegionSelectionWindow(display, dialog)
                {
                    Owner = dialog,
                    ShowActivated = false
                };
                overlay.Show();
            }
        };
        return dialog.ShowDialog() == true ? dialog.selection : null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 모니터 위치와 크기는 배율이 적용되기 전의 화면 픽셀 좌표입니다.
        const uint noZOrder = 0x0004;
        var bounds = display.Bounds;
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
            bounds.X, bounds.Y, bounds.Width, bounds.Height, noZOrder);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        startPoint = e.GetPosition(this);
        SelectionBox.Width = 0;
        SelectionBox.Height = 0;
        SelectionBox.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionBox, startPoint.X);
        Canvas.SetTop(SelectionBox, startPoint.Y);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured)
        {
            var bounds = GetSelection(e.GetPosition(this));
            Canvas.SetLeft(SelectionBox, bounds.Left);
            Canvas.SetTop(SelectionBox, bounds.Top);
            SelectionBox.Width = bounds.Width;
            SelectionBox.Height = bounds.Height;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured)
        {
            return;
        }

        ReleaseMouseCapture();
        var bounds = GetSelection(e.GetPosition(this));
        if (bounds.Width < 2 || bounds.Height < 2)
        {
            SelectionBox.Visibility = Visibility.Collapsed;
            return;
        }

        var topLeft = PointToScreen(bounds.TopLeft);
        var bottomRight = PointToScreen(bounds.BottomRight);
        var screen = display.Bounds;
        int left = Math.Clamp((int)Math.Floor(topLeft.X) - screen.X, 0, screen.Width);
        int top = Math.Clamp((int)Math.Floor(topLeft.Y) - screen.Y, 0, screen.Height);
        int right = Math.Clamp((int)Math.Floor(bottomRight.X) - screen.X, 0, screen.Width);
        int bottom = Math.Clamp((int)Math.Floor(bottomRight.Y) - screen.Y, 0, screen.Height);
        if (right <= left || bottom <= top) return;

        dialog.selection = (display, new ScreenRect(left, top, right - left, bottom - top));
        dialog.DialogResult = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Tab) e.Handled = true;
        else if (e.Key == Key.Escape)
        {
            dialog.DialogResult = false;
            e.Handled = true;
        }
    }

    private Rect GetSelection(Point position)
    {
        var endPoint = new Point(Math.Clamp(position.X, 0, ActualWidth), Math.Clamp(position.Y, 0, ActualHeight));
        return new Rect(startPoint, endPoint);
    }
}
