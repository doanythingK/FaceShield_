using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using FaceShield.ViewModels.Workspace;
using System;

namespace FaceShield.Views.Workspace;

public partial class FramePreviewView : UserControl
{
    private FramePreviewViewModel? _vm;
    private bool _isViewModelSubscribed;
    private bool _isAttachedToVisualTree;
    private bool _isStrokeActive;
    private Point? _lastImagePoint;

    public FramePreviewView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        AttachedToVisualTree += (_, _) =>
        {
            _isAttachedToVisualTree = true;
            SubscribeToViewModel();
            UpdateOverlay();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isAttachedToVisualTree = false;
            UnsubscribeFromViewModel();
            _isStrokeActive = false;
            _lastImagePoint = null;
            SetBrushCursorVisible(false);
        };
        LayoutUpdated += (_, __) => UpdateOverlay();
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        UpdateBrushCursor(e);
        var point = e.GetCurrentPoint(this);
        if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed)
            return;

        if (Forward(e, isPressed: true))
        {
            _isStrokeActive = true;
            CapturePointerToInputLayer(sender, e);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        UpdateBrushCursor(e);
        var point = e.GetCurrentPoint(this);
        if (_isStrokeActive)
        {
            if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed)
            {
                ForceReleaseStrokeFromLastPoint();
                _isStrokeActive = false;
                _lastImagePoint = null;
                e.Pointer.Capture(null);
                return;
            }

            if (!Forward(e, clampToImage: true))
            {
                ForceReleaseStrokeFromLastPoint();
                _isStrokeActive = false;
                _lastImagePoint = null;
                e.Pointer.Capture(null);
            }
            return;
        }

        if (point.Properties.IsLeftButtonPressed && Forward(e, isPressed: true))
        {
            _isStrokeActive = true;
            CapturePointerToInputLayer(sender, e);
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        UpdateBrushCursor(e);
        if (_isStrokeActive)
        {
            if (!Forward(e, isReleased: true, clampToImage: true))
                ForceReleaseStrokeFromLastPoint();
            _isStrokeActive = false;
            _lastImagePoint = null;
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void OnPointerExited(object? sender, PointerEventArgs e)
    {
        if (_isStrokeActive && e.Pointer.Captured != null)
        {
            SetBrushCursorVisible(false);
            return;
        }
        if (_isStrokeActive)
        {
            ForceReleaseStrokeFromLastPoint();
            _isStrokeActive = false;
            _lastImagePoint = null;
            e.Pointer.Capture(null);
        }
        SetBrushCursorVisible(false);
    }

    private static void CapturePointerToInputLayer(object? sender, PointerEventArgs e)
    {
        if (sender is IInputElement inputLayer)
            e.Pointer.Capture(inputLayer);
    }

    private bool Forward(
        PointerEventArgs e,
        bool isPressed = false,
        bool isReleased = false,
        bool clampToImage = false)
    {
        if (DataContext is not FramePreviewViewModel vm)
            return false;

        if (vm.FrameBitmap is null)
            return false;

        // ✅ Image 컨트롤을 기준 좌표계로 사용해야 함
        var img = this.FindControl<Image>("FrameImage");
        if (img is null)
            return false;

        // 레이아웃 완료 전이면 Bounds가 0일 수 있음
        if (img.Bounds.Width <= 0 || img.Bounds.Height <= 0)
            return false;

        // ✅ 포인터 위치도 Image 기준으로 받는다 (기존 코드의 핵심 문제)
        var imagePoint = e.GetPosition(img);

        double imgW = vm.FrameBitmap.PixelSize.Width;
        double imgH = vm.FrameBitmap.PixelSize.Height;

        if (imgW <= 0 || imgH <= 0)
            return false;

        double scale = Math.Min(
            img.Bounds.Width / imgW,
            img.Bounds.Height / imgH);

        double renderW = imgW * scale;
        double renderH = imgH * scale;

        double offsetX = (img.Bounds.Width - renderW) / 2;
        double offsetY = (img.Bounds.Height - renderH) / 2;

        double x = (imagePoint.X - offsetX) / scale;
        double y = (imagePoint.Y - offsetY) / scale;

        if (clampToImage)
        {
            x = Math.Clamp(x, 0, Math.Max(0, imgW - 1));
            y = Math.Clamp(y, 0, Math.Max(0, imgH - 1));
        }
        else if (x < 0 || y < 0 || x >= imgW || y >= imgH)
        {
            return false;
        }

        var p = new Point(x, y);
        _lastImagePoint = p;

        if (isPressed)
            vm.OnPointerPressed(p);
        else if (isReleased)
            vm.OnPointerReleased(p);
        else
            vm.OnPointerMoved(p);
        return true;
    }

    private void ForceReleaseStrokeFromLastPoint()
    {
        if (DataContext is not FramePreviewViewModel vm)
            return;
        if (!_lastImagePoint.HasValue)
            return;

        vm.OnPointerReleased(_lastImagePoint.Value);
    }

    private void UpdateBrushCursor(PointerEventArgs e)
    {
        if (DataContext is not FramePreviewViewModel vm)
        {
            SetBrushCursorVisible(false);
            return;
        }

        if (!vm.ShowBrushCursor || vm.FrameBitmap is null)
        {
            SetBrushCursorVisible(false);
            return;
        }

        var img = this.FindControl<Image>("FrameImage");
        if (img is null)
        {
            SetBrushCursorVisible(false);
            return;
        }

        if (img.Bounds.Width <= 0 || img.Bounds.Height <= 0)
        {
            SetBrushCursorVisible(false);
            return;
        }

        double imgW = vm.FrameBitmap.PixelSize.Width;
        double imgH = vm.FrameBitmap.PixelSize.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            SetBrushCursorVisible(false);
            return;
        }

        var imagePoint = e.GetPosition(img);
        double scale = Math.Min(
            img.Bounds.Width / imgW,
            img.Bounds.Height / imgH);

        double renderW = imgW * scale;
        double renderH = imgH * scale;

        double offsetX = (img.Bounds.Width - renderW) / 2;
        double offsetY = (img.Bounds.Height - renderH) / 2;

        double x = (imagePoint.X - offsetX);
        double y = (imagePoint.Y - offsetY);

        if (x < 0 || y < 0 || x >= renderW || y >= renderH)
        {
            SetBrushCursorVisible(false);
            return;
        }

        var controlPoint = e.GetPosition(this);
        double diameter = Math.Max(1, vm.BrushDiameter * scale);

        if (this.FindControl<Ellipse>("BrushCursor") is { } cursor)
        {
            cursor.Width = diameter;
            cursor.Height = diameter;
            Canvas.SetLeft(cursor, controlPoint.X - diameter / 2);
            Canvas.SetTop(cursor, controlPoint.Y - diameter / 2);
            cursor.IsVisible = true;
        }
    }

    private void SetBrushCursorVisible(bool isVisible)
    {
        if (this.FindControl<Ellipse>("BrushCursor") is { } cursor)
            cursor.IsVisible = isVisible;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        UnsubscribeFromViewModel();
        _vm = DataContext as FramePreviewViewModel;
        SubscribeToViewModel();
        UpdateOverlay();
    }

    private void SubscribeToViewModel()
    {
        if (!_isAttachedToVisualTree || _vm == null || _isViewModelSubscribed)
            return;

        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _isViewModelSubscribed = true;
    }

    private void UnsubscribeFromViewModel()
    {
        if (_vm == null || !_isViewModelSubscribed)
            return;

        _vm.PropertyChanged -= OnViewModelPropertyChanged;
        _isViewModelSubscribed = false;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FramePreviewViewModel.PreviewBitmap))
        {
            // WriteableBitmap in-place pixel updates keep the same object reference,
            // so Avalonia Image.Source binding will not repaint without an explicit invalidate.
            this.FindControl<Image>("FrameImage")?.InvalidateVisual();
        }
        else if (e.PropertyName == nameof(FramePreviewViewModel.ShowBrushCursor))
        {
            if (_vm != null && !_vm.ShowBrushCursor)
                SetBrushCursorVisible(false);
        }
        else if (e.PropertyName == nameof(FramePreviewViewModel.DetectionRects) ||
            e.PropertyName == nameof(FramePreviewViewModel.ShowDetectionOverlay) ||
            e.PropertyName == nameof(FramePreviewViewModel.FrameBitmap))
        {
            UpdateOverlay();
        }
    }

    private void UpdateOverlay()
    {
        if (this.FindControl<Canvas>("OverlayCanvas") is not { } canvas)
            return;

        if (DataContext is not FramePreviewViewModel vm ||
            vm.FrameBitmap is null ||
            !vm.ShowDetectionOverlay ||
            vm.DetectionRects.Count == 0)
        {
            canvas.Children.Clear();
            canvas.IsVisible = false;
            return;
        }

        var img = this.FindControl<Image>("FrameImage");
        if (img is null || img.Bounds.Width <= 0 || img.Bounds.Height <= 0)
        {
            canvas.Children.Clear();
            canvas.IsVisible = false;
            return;
        }

        double imgW = vm.FrameBitmap.PixelSize.Width;
        double imgH = vm.FrameBitmap.PixelSize.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            canvas.Children.Clear();
            canvas.IsVisible = false;
            return;
        }

        double scale = Math.Min(
            img.Bounds.Width / imgW,
            img.Bounds.Height / imgH);

        double renderW = imgW * scale;
        double renderH = imgH * scale;

        double offsetX = img.Bounds.X + (img.Bounds.Width - renderW) / 2;
        double offsetY = img.Bounds.Y + (img.Bounds.Height - renderH) / 2;

        canvas.Children.Clear();
        canvas.IsVisible = true;

        foreach (var rect in vm.DetectionRects)
        {
            var overlay = new Rectangle
            {
                Width = rect.Width * scale,
                Height = rect.Height * scale,
                Stroke = Brushes.Lime,
                StrokeThickness = 1.5,
                Fill = Brushes.Transparent
            };

            Canvas.SetLeft(overlay, offsetX + rect.X * scale);
            Canvas.SetTop(overlay, offsetY + rect.Y * scale);
            canvas.Children.Add(overlay);
        }
    }
}
