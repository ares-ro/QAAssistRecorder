using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arrow = System.Windows.Shapes.Path;
using Ellipse = System.Windows.Shapes.Ellipse;
using Rectangle = System.Windows.Shapes.Rectangle;
using Shape = System.Windows.Shapes.Shape;

namespace QAAssistRecorder;

public partial class MainWindow
{
    private const int HistoryLimit = 100;

    private readonly record struct TextFormat(bool Bold, bool Italic, bool Underline, bool Strike);
    private sealed record DrawingState(Type Kind, Point Start, Point End, Brush Color,
        double Size, string? Text, TextFormat Format = default);
    private readonly List<ImmutableList<DrawingState>> drawingHistory = [ImmutableList<DrawingState>.Empty];
    private int drawingHistoryIndex;
    private DrawingState? copiedDrawing;
    private Size copiedTextSize;

    private Point drawingStart;
    private Vector handleOffset;
    private enum DragMode { None, Create, Move, Start, End }
    private DragMode dragMode;
    private FrameworkElement? selectedDrawing;

    private static (Point Start, Point End) GetEndpoints(FrameworkElement shape) =>
        ((Point, Point))shape.Tag;

    private static DrawingState ReadDrawing(UIElement item)
    {
        if (item is TextBlock text)
            return new(text.GetType(), new Point(Canvas.GetLeft(text), Canvas.GetTop(text)), default,
                text.Foreground, text.FontSize, text.Text, (TextFormat)text.Tag);

        var shape = (Shape)item;
        var (start, end) = GetEndpoints(shape);
        return new(shape.GetType(), start, end, shape.Stroke ?? shape.Fill, shape.StrokeThickness, null);
    }

    private FrameworkElement AddDrawing(DrawingState state)
    {
        FrameworkElement item;
        if (state.Text != null)
        {
            item = new TextBlock
            {
                Text = state.Text, Foreground = state.Color, FontSize = state.Size,
                Background = Brushes.Transparent, Padding = new Thickness(3, 1, 3, 1),
                TextWrapping = TextWrapping.Wrap, MaxWidth = PhotoSurface.Width - state.Start.X
            };
            ApplyTextFormat(item, state.Format);
            Canvas.SetLeft(item, state.Start.X);
            Canvas.SetTop(item, state.Start.Y);
        }
        else
        {
            Shape shape = state.Kind == typeof(Arrow) ? new Arrow()
                : state.Kind == typeof(Ellipse) ? new Ellipse()
                : new Rectangle();
            shape.Stroke = state.Color;
            shape.StrokeThickness = state.Size;
            shape.Fill = Brushes.Transparent;
            SetShape(shape, state.Start, state.End);
            item = shape;
        }
        item.Cursor = Cursors.SizeAll;
        DrawingLayer.Children.Add(item);
        return item;
    }

    private void CommitDrawing(FrameworkElement item, bool remove = false)
    {
        // 한 번에 한 항목만 변경하고 나머지 이력은 공유합니다.
        var previous = drawingHistory[drawingHistoryIndex];
        int index = DrawingLayer.Children.IndexOf(item);
        if (index < 0) return;

        ImmutableList<DrawingState> state;
        if (remove)
        {
            DrawingLayer.Children.RemoveAt(index);
            state = previous.RemoveAt(index);
        }
        else
        {
            var drawing = ReadDrawing(item);
            if (index == previous.Count) state = previous.Add(drawing);
            else if (previous[index] == drawing) state = previous;
            else state = previous.SetItem(index, drawing);
        }

        if (state != previous)
        {
            drawingHistory.RemoveRange(drawingHistoryIndex + 1, drawingHistory.Count - drawingHistoryIndex - 1);
            drawingHistory.Add(state);
            drawingHistoryIndex++;
            if (drawingHistoryIndex > HistoryLimit)
            {
                drawingHistory.RemoveAt(0);
                drawingHistoryIndex--;
            }
        }
        UpdateEditActions();
    }

    private void RestoreDrawings(int index)
    {
        dragMode = DragMode.None;
        DrawingLayer.ReleaseMouseCapture();
        SelectDrawing(null);
        DrawingLayer.Children.Clear();
        var previous = drawingHistory[drawingHistoryIndex];
        var restored = drawingHistory[index];
        int changed = -1;
        for (int i = 0; i < restored.Count; i++)
        {
            AddDrawing(restored[i]);
            if (changed < 0 && (i >= previous.Count || restored[i] != previous[i])) changed = i;
        }
        if (index != drawingHistoryIndex && restored.Count > 0)
        {
            if (restored.Count < previous.Count || changed < 0) changed = restored.Count - 1;
            SelectDrawing((FrameworkElement)DrawingLayer.Children[changed]);
        }
        drawingHistoryIndex = index;
        UpdateEditActions();
    }

    private void DrawingCommand_Click(object sender, RoutedEventArgs e)
    {
        if (dragMode != DragMode.None) return;
        DrawingLayer.Focus();
        if (sender == UndoDrawing && drawingHistoryIndex > 0) RestoreDrawings(drawingHistoryIndex - 1);
        else if (sender == RedoDrawing && drawingHistoryIndex + 1 < drawingHistory.Count) RestoreDrawings(drawingHistoryIndex + 1);
        else if (sender == DeleteDrawing && selectedDrawing != null)
        {
            CommitDrawing(selectedDrawing, remove: true);
            SelectDrawing(null);
        }
    }

    private void HandleEditorKey(KeyEventArgs e)
    {
        if (!PhotoSurface.IsVisible) return;
        if (!DrawingLayer.IsKeyboardFocused && dragMode == DragMode.None
            && !StrokeSize.IsMouseCaptureWithin && !TextSize.IsMouseCaptureWithin) return;
        if (e.Key == Key.Escape)
        {
            if (StrokeSize.IsMouseCaptureWithin || TextSize.IsMouseCaptureWithin)
            {
                RestoreDrawings(drawingHistoryIndex);
                Mouse.Capture(null);
            }
            else if (dragMode != DragMode.None) RestoreDrawings(drawingHistoryIndex);
            else SelectDrawing(null);
        }
        else if (dragMode != DragMode.None || StrokeSize.IsMouseCaptureWithin || TextSize.IsMouseCaptureWithin) return;
        else if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            DrawingCommand_Click(DeleteDrawing, e);
        else if (Keyboard.Modifiers != ModifierKeys.Control) return;
        else if (e.Key == Key.Z) DrawingCommand_Click(UndoDrawing, e);
        else if (e.Key == Key.Y) DrawingCommand_Click(RedoDrawing, e);
        else if (e.Key == Key.C && selectedDrawing != null)
        {
            copiedDrawing = ReadDrawing(selectedDrawing);
            if (selectedDrawing is TextBlock text) copiedTextSize = text.DesiredSize;
        }
        else if (e.Key == Key.V && copiedDrawing is { } copy)
        {
            var bounds = copy.Text == null ? new Rect(copy.Start, copy.End) : new Rect(copy.Start, copiedTextSize);
            static double Offset(double start, double space) => space >= 16 ? 16 : -Math.Min(16, start);
            var offset = new Vector(Offset(bounds.Left, PhotoSurface.Width - bounds.Right),
                Offset(bounds.Top, PhotoSurface.Height - bounds.Bottom));
            copiedDrawing = copy with { Start = copy.Start + offset, End = copy.End + offset };
            var pasted = AddDrawing(copiedDrawing);
            SelectDrawing(pasted);
            CommitDrawing(pasted);
        }
    }

    private bool HasEdits => DrawingLayer.Children.Cast<UIElement>().Any(item =>
        item is not TextBox input || !string.IsNullOrWhiteSpace(input.Text));

    private void UpdateEditActions()
    {
        EditActions.IsEnabled = HasEdits;
        UndoDrawing.IsEnabled = drawingHistoryIndex > 0;
        RedoDrawing.IsEnabled = drawingHistoryIndex + 1 < drawingHistory.Count;
    }

    private void ClearEdits()
    {
        DrawingLayer.ReleaseMouseCapture();
        SelectDrawing(null);
        DrawingLayer.Children.Clear();
        drawingHistory.Clear();
        drawingHistory.Add(ImmutableList<DrawingState>.Empty);
        drawingHistoryIndex = 0;
        copiedDrawing = null;
        UpdateEditActions();
    }

    private void CancelEdits_Click(object sender, RoutedEventArgs e) => ConfirmDiscardEdits();

    private void SaveEdits_Click(object sender, RoutedEventArgs e)
    {
        if (MediaGrid.SelectedItem is not FileInfo file || EditorImage.Source is not BitmapSource photo
            || DrawingLayer.Children.Count == 0) return;

        string question = $"‘{file.Name}’ 원본을 편집한 사진으로 덮어쓰시겠습니까?";
        ShowAppDialog("사진 저장", question, () => SavePhoto(file, photo));
    }

    private async void SavePhoto(FileInfo file, BitmapSource photo)
    {
        SetImageSaving(true);
        try
        {
            var result = RenderPhoto(photo);
            result.Freeze();
            await Task.Run(() => SavePng(file.FullName, result, overwrite: true));
            ClearEdits();
            if (!closePending) RefreshMedia(file.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                      or ArgumentException or InvalidOperationException or COMException)
        {
            closePending = false;
            ShowAppDialog("사진 저장", $"사진을 저장하지 못했습니다.\n{error.Message}", warning: true);
        }
        finally
        {
            SetImageSaving(false);
        }
    }

    private RenderTargetBitmap RenderPhoto(BitmapSource photo)
    {
        DrawingLayer.UpdateLayout();
        var bounds = new Rect(0, 0, photo.PixelWidth, photo.PixelHeight);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(photo, bounds);
            context.DrawRectangle(new VisualBrush(DrawingLayer) { Stretch = Stretch.Fill }, null, bounds);
        }
        var result = new RenderTargetBitmap(photo.PixelWidth, photo.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        return result;
    }

    private void DrawingTool_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (PhotoSurface.IsVisible) DrawingLayer.Focus();
    }

    private void DrawingTool_Changed(object sender, RoutedEventArgs e)
    {
        if (IsInitialized) SelectDrawing(null);
    }

    private void SelectDrawing(FrameworkElement? item)
    {
        DeleteDrawing.IsEnabled = false;
        selectedDrawing = null;
        DrawingSelection.Visibility = Visibility.Collapsed;
        if (item == null) return;

        var tool = item switch
        {
            Rectangle => RectangleTool,
            Ellipse => EllipseTool,
            Arrow => ArrowTool,
            _ => TextTool
        };
        tool.IsChecked = true;
        var color = item is Shape shape ? shape.Stroke ?? shape.Fill : ((TextBlock)item).Foreground;
        if (color is SolidColorBrush current)
            DrawingColor.SelectedItem = DrawingColor.Items.Cast<ListBoxItem>()
                .FirstOrDefault(i => i.Background is SolidColorBrush brush && brush.Color == current.Color);
        if (item is TextBlock text)
        {
            TextSize.Value = text.FontSize;
            var format = (TextFormat)text.Tag;
            BoldToggle.IsChecked = format.Bold;
            ItalicToggle.IsChecked = format.Italic;
            UnderlineToggle.IsChecked = format.Underline;
            StrikeToggle.IsChecked = format.Strike;
        }
        else
            StrokeSize.Value = ((Shape)item).StrokeThickness;
        DeleteDrawing.IsEnabled = true;
        selectedDrawing = item;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        if (selectedDrawing == null) return;
        bool isText = selectedDrawing is TextBlock;
        StartHandle.Visibility = EndHandle.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        bool fourCorners = selectedDrawing is Rectangle or Ellipse;
        OtherStartHandle.Visibility = OtherEndHandle.Visibility = fourCorners ? Visibility.Visible : Visibility.Collapsed;
        Rect bounds;
        if (isText)
        {
            selectedDrawing.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var origin = new Point(Canvas.GetLeft(selectedDrawing), Canvas.GetTop(selectedDrawing));
            bounds = new Rect(origin, selectedDrawing.DesiredSize);
        }
        else
        {
            var (start, end) = GetEndpoints(selectedDrawing);
            bounds = new Rect(start, end);
            bool descending = (end.X - start.X) * (end.Y - start.Y) >= 0;
            StartHandle.Cursor = EndHandle.Cursor = !fourCorners ? Cursors.Cross
                : descending ? Cursors.SizeNWSE : Cursors.SizeNESW;
            if (dragMode is DragMode.Start or DragMode.End) DrawingLayer.Cursor = StartHandle.Cursor;
            PlaceHandle(StartHandle, start.X, start.Y);
            PlaceHandle(EndHandle, end.X, end.Y);
            if (fourCorners)
            {
                OtherStartHandle.Cursor = OtherEndHandle.Cursor = descending ? Cursors.SizeNESW : Cursors.SizeNWSE;
                PlaceHandle(OtherStartHandle, start.X, end.Y);
                PlaceHandle(OtherEndHandle, end.X, start.Y);
            }
        }

        static void PlaceHandle(FrameworkElement handle, double x, double y)
        {
            Canvas.SetLeft(handle, x - handle.Width / 2);
            Canvas.SetTop(handle, y - handle.Height / 2);
        }

        bounds.Inflate(4, 4);
        Canvas.SetLeft(SelectionOutline, bounds.Left);
        Canvas.SetTop(SelectionOutline, bounds.Top);
        SelectionOutline.Width = bounds.Width;
        SelectionOutline.Height = bounds.Height;
        DrawingSelection.Visibility = Visibility.Visible;
    }

    private TextFormat CurrentTextFormat => new(BoldToggle.IsChecked == true, ItalicToggle.IsChecked == true,
        UnderlineToggle.IsChecked == true, StrikeToggle.IsChecked == true);

    private static void ApplyTextFormat(FrameworkElement element, TextFormat format)
    {
        element.Tag = format;
        element.SetValue(TextBlock.FontWeightProperty, format.Bold ? FontWeights.Bold : FontWeights.Normal);
        element.SetValue(TextBlock.FontStyleProperty, format.Italic ? FontStyles.Italic : FontStyles.Normal);
        var decorations = new TextDecorationCollection();
        if (format.Underline) decorations.Add(TextDecorations.Underline[0]);
        if (format.Strike) decorations.Add(TextDecorations.Strikethrough[0]);
        if (element is TextBlock text) text.TextDecorations = decorations;
        else ((TextBox)element).TextDecorations = decorations;
    }

    private void DrawingColor_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DrawingColor.ContainerFromElement((DependencyObject)e.OriginalSource) is not ListBoxItem swatch) return;
        if (PhotoSurface.IsVisible && !DrawingLayer.IsKeyboardFocusWithin) DrawingLayer.Focus();
        swatch.IsSelected = true;
        e.Handled = true;
    }

    private void TextFormat_Click(object sender, RoutedEventArgs e)
    {
        if (DrawingLayer.Children.OfType<TextBox>().FirstOrDefault() is { } editor)
        {
            ApplyTextFormat(editor, CurrentTextFormat);
            return;
        }

        if (selectedDrawing is not TextBlock text || dragMode != DragMode.None) return;
        ApplyTextFormat(text, CurrentTextFormat);
        UpdateSelection();
        CommitDrawing(text);
    }

    private void DrawingOption_Changed(object sender, RoutedEventArgs e)
    {
        if (DrawingLayer == null) return;
        if (DrawingLayer.Children.OfType<TextBox>().FirstOrDefault() is { } input)
        {
            if (sender == TextSize) input.FontSize = TextSize.Value;
            if (sender == DrawingColor && DrawingColor.SelectedItem is ListBoxItem swatch)
                input.Foreground = input.CaretBrush = swatch.Background;
            return;
        }
        if (dragMode != DragMode.None || selectedDrawing == null || DrawingColor.SelectedItem is not ListBoxItem color) return;
        if (selectedDrawing is TextBlock label)
        {
            label.Foreground = color.Background;
            label.FontSize = TextSize.Value;
        }
        else if (selectedDrawing is Shape shape)
        {
            shape.Stroke = color.Background;
            shape.StrokeThickness = StrokeSize.Value;
            var (start, end) = GetEndpoints(shape);
            SetShape(shape, start, end);
        }
        UpdateSelection();
        if (sender is not Slider { IsMouseCaptureWithin: true }) CommitDrawing(selectedDrawing);
    }

    private void DrawingSlider_Released(object sender, MouseEventArgs e)
    {
        if (selectedDrawing != null && dragMode == DragMode.None && selectedDrawing.IsVisible)
            CommitDrawing(selectedDrawing);
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (AppDialog.IsVisible || !PhotoSurface.IsVisible || PhotoSurface.IsMouseOver || DrawingOptions.IsMouseOver)
            return;

        if (DrawingLayer.IsKeyboardFocusWithin && Keyboard.FocusedElement is TextBox)
            DrawingLayer.Focus();
        SelectDrawing(null);
    }

    private void Drawing_Start(object sender, MouseButtonEventArgs e)
    {
        if (EditorImage.Source == null) return;
        var input = Keyboard.FocusedElement as TextBox;
        if (input?.IsMouseOver == true) return;
        bool editingText = input != null && DrawingLayer.IsKeyboardFocusWithin;
        DrawingLayer.Focus();
        drawingStart = e.GetPosition(DrawingLayer);
        e.Handled = true;
        if (e.OriginalSource is Ellipse handle && handle.Parent == DrawingSelection
            && selectedDrawing is Shape selected)
        {
            var (start, end) = GetEndpoints(selected);
            if (handle == OtherStartHandle || handle == OtherEndHandle)
            {
                // 다른 대각선으로 바꿔도 사각형과 타원의 위치와 크기는 같습니다.
                (start.Y, end.Y) = (end.Y, start.Y);
                selected.Tag = (start, end);
            }
            dragMode = handle == StartHandle || handle == OtherStartHandle ? DragMode.Start : DragMode.End;
            handleOffset = (dragMode == DragMode.Start ? start : end) - drawingStart;
        }
        else if (e.OriginalSource is FrameworkElement item && item.Parent == DrawingLayer)
        {
            SelectDrawing(item);
            if (item is TextBlock label && e.ClickCount == 2)
            {
                EditText(label);
                return;
            }
            dragMode = DragMode.Move;
        }
        else
        {
            bool deselectText = editingText || selectedDrawing is TextBlock;
            SelectDrawing(null);
            if (deselectText) return;
            if (TextTool.IsChecked == true)
            {
                EditText(null);
                return;
            }
            var kind = ArrowTool.IsChecked == true ? typeof(Arrow)
                : EllipseTool.IsChecked == true ? typeof(Ellipse)
                : typeof(Rectangle);
            var color = (DrawingColor.SelectedItem as ListBoxItem)?.Background ?? Brushes.Red;
            selectedDrawing = AddDrawing(new DrawingState(kind, drawingStart, drawingStart, color, StrokeSize.Value, null));
            dragMode = DragMode.Create;
        }
        DrawingLayer.Cursor = dragMode == DragMode.Move ? Cursors.SizeAll : Cursors.Cross;
        if (dragMode is DragMode.Start or DragMode.End) DrawingLayer.Cursor = ((FrameworkElement)e.OriginalSource).Cursor;
        DrawingLayer.CaptureMouse();
    }

    private void EditText(TextBlock? label)
    {
        DrawingSelection.Visibility = Visibility.Collapsed;
        double size = TextSize.Value;
        var color = (DrawingColor.SelectedItem as ListBoxItem)?.Background ?? Brushes.Red;
        var input = new TextBox
        {
            Text = label?.Text ?? "", FontSize = size, Foreground = color,
            Background = Brushes.Transparent,
            CaretBrush = color,
            BorderBrush = (Brush)FindResource("ControlFocusBrush"), BorderThickness = new Thickness(1),
            Padding = new Thickness(0),
            MinWidth = size * 3, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, Cursor = Cursors.IBeam
        };
        ApplyTextFormat(input, CurrentTextFormat);
        double x = drawingStart.X;
        double y = drawingStart.Y;
        if (label == null)
        {
            x = Math.Clamp(x, 0, Math.Max(0, PhotoSurface.Width - size * 3));
            y = Math.Clamp(y, 0, Math.Max(0, PhotoSurface.Height - size * 1.5));
        }
        else
        {
            x = Canvas.GetLeft(label);
            y = Canvas.GetTop(label);
            label.Visibility = Visibility.Collapsed;
        }
        input.MaxWidth = PhotoSurface.Width - x;
        input.MinWidth = Math.Min(input.MinWidth, input.MaxWidth);
        Canvas.SetLeft(input, x);
        Canvas.SetTop(input, y);
        input.TextChanged += (_, _) => UpdateEditActions();
        input.PreviewKeyDown += (_, key) =>
        {
            if (key.Key == Key.Escape)
            {
                input.Text = label?.Text ?? "";
                if (label != null)
                {
                    input.Tag = label.Tag;
                    input.Foreground = label.Foreground;
                    input.FontSize = label.FontSize;
                }
                SelectDrawing(null);
            }
            else if (key.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            key.Handled = true;
            DrawingLayer.Focus();
        };
        input.LostKeyboardFocus += (_, _) => FinishTextEdit(input, label);
        input.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        DrawingLayer.Children.Add(input);
    }

    private void FinishTextEdit(TextBox input, TextBlock? label)
    {
        if (!DrawingLayer.Children.Contains(input)) return;
        DrawingLayer.Children.Remove(input);
        if (string.IsNullOrWhiteSpace(input.Text))
        {
            if (label != null) CommitDrawing(label, remove: true);
            else UpdateEditActions();
            if (selectedDrawing == label) SelectDrawing(null);
            return;
        }
        if (label == null)
        {
            var origin = new Point(Canvas.GetLeft(input), Canvas.GetTop(input));
            label = (TextBlock)AddDrawing(new DrawingState(typeof(TextBlock), origin, default,
                input.Foreground, input.FontSize, input.Text, (TextFormat)input.Tag));
        }
        else
        {
            label.Text = input.Text;
            label.FontSize = input.FontSize;
            label.Foreground = input.Foreground;
            ApplyTextFormat(label, (TextFormat)input.Tag);
        }
        label.Visibility = Visibility.Visible;
        if (selectedDrawing == label) UpdateSelection();
        CommitDrawing(label);
    }

    private static void SetShape(Shape shape, Point start, Point end)
    {
        shape.Tag = (start, end);
        if (shape is Arrow arrow)
        {
            var direction = end - start;
            double length = direction.Length;
            if (length < 1)
            {
                arrow.Data = null;
                return;
            }
            direction /= length;
            var normal = new Vector(-direction.Y, direction.X);
            double head = Math.Min(length * 0.4, arrow.StrokeThickness * 4);
            double halfWidth = Math.Min(arrow.StrokeThickness / 2, head / 4);
            var side = normal * halfWidth;
            var wing = normal * (head * 0.6);
            var neck = end - direction * head;

            // 선의 바깥쪽이 끝점을 넘지 않도록 화살촉과 몸통을 하나의 윤곽으로 그립니다.
            var outline = new StreamGeometry();
            using (var path = outline.Open())
            {
                path.BeginFigure(end, true, true);
                path.LineTo(neck + wing, false, false);
                path.LineTo(neck + side, false, false);
                path.LineTo(start + side, false, false);
                path.LineTo(start - side, false, false);
                path.LineTo(neck - side, false, false);
                path.LineTo(neck - wing, false, false);
            }
            arrow.Fill = arrow.Stroke ?? arrow.Fill;
            arrow.Stroke = null;
            arrow.Data = outline;
            return;
        }
        var bounds = new Rect(start, end);
        Canvas.SetLeft(shape, bounds.Left);
        Canvas.SetTop(shape, bounds.Top);
        shape.Width = bounds.Width;
        shape.Height = bounds.Height;
    }

    private void Drawing_Move(object sender, MouseEventArgs e)
    {
        if (dragMode == DragMode.None || selectedDrawing == null) return;
        var point = e.GetPosition(DrawingLayer);
        if (dragMode is DragMode.Start or DragMode.End) point += handleOffset;
        point.X = Math.Clamp(point.X, 0, DrawingLayer.ActualWidth);
        point.Y = Math.Clamp(point.Y, 0, DrawingLayer.ActualHeight);
        var offset = point - drawingStart;
        if (dragMode == DragMode.Create)
        {
            SetShape((Shape)selectedDrawing, drawingStart, point);
            return;
        }
        if (selectedDrawing is TextBlock label)
        {
            double x = Math.Clamp(Canvas.GetLeft(label) + offset.X, 0, Math.Max(0, PhotoSurface.Width - label.ActualWidth));
            Canvas.SetLeft(label, x);
            double y = Math.Clamp(Canvas.GetTop(label) + offset.Y, 0, Math.Max(0, PhotoSurface.Height - label.ActualHeight));
            Canvas.SetTop(label, y);
            label.MaxWidth = PhotoSurface.Width - x;
        }
        else
        {
            var (start, end) = GetEndpoints(selectedDrawing);
            if (dragMode == DragMode.Move)
            {
                var bounds = new Rect(start, end);
                offset.X = Math.Clamp(offset.X, -bounds.Left, DrawingLayer.ActualWidth - bounds.Right);
                offset.Y = Math.Clamp(offset.Y, -bounds.Top, DrawingLayer.ActualHeight - bounds.Bottom);
                start += offset;
                end += offset;
            }
            else if (dragMode == DragMode.Start) start = point;
            else end = point;
            if (dragMode == DragMode.Move || IsValidShape((Shape)selectedDrawing, start, end))
                SetShape((Shape)selectedDrawing, start, end);
        }
        drawingStart = point;
        UpdateSelection();
    }

    private static bool IsValidShape(Shape shape, Point start, Point end) =>
        shape is Arrow ? (end - start).Length > 1 :
        Math.Min(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y)) > shape.StrokeThickness;

    private void Drawing_End(object sender, MouseButtonEventArgs e)
    {
        if (dragMode == DragMode.None) return;
        Drawing_Move(sender, e);
        var drawing = selectedDrawing;
        if (dragMode == DragMode.Create && drawing is Shape shape)
        {
            var (start, end) = GetEndpoints(shape);
            if (!IsValidShape(shape, start, end))
            {
                DrawingLayer.Children.Remove(shape);
                drawing = null;
            }
            SelectDrawing(drawing);
        }
        dragMode = DragMode.None;
        DrawingLayer.ReleaseMouseCapture();
        if (drawing != null) CommitDrawing(drawing);
    }

    private void Drawing_Cancel(object sender, MouseEventArgs e)
    {
        DrawingLayer.Cursor = Cursors.Cross;
        if (dragMode != DragMode.None) RestoreDrawings(drawingHistoryIndex);
    }
}
