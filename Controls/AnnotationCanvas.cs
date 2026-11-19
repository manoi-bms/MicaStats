using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Kil0bitSystemMonitor.Services.Capture;

// System.Drawing / System.Windows.Forms are in global scope; bind the shared names to WPF.
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using Cursors = System.Windows.Input.Cursors;

namespace Kil0bitSystemMonitor.Controls
{
    /// <summary>
    /// The editing surface: the captured image plus its annotations, with the active tool bound
    /// to the mouse.
    ///
    /// <para>
    /// The canvas works in image pixels and applies a single zoom transform at draw time, so a
    /// mark placed at 40% zoom lands on exactly the pixel the user pointed at. Export runs the
    /// very same <see cref="AnnotationRenderer"/> at native resolution — the screen is a preview
    /// of the file, not a separate drawing path that might disagree with it.
    /// </para>
    /// </summary>
    public sealed class AnnotationCanvas : FrameworkElement
    {
        private readonly AnnotationRenderer.RedactionCache _redactions = new();

        private Annotation? _preview;
        private List<ImgPoint>? _stroke;
        private ImgPoint _dragStart;
        private bool _dragging;
        private PixelRect _cropPreview;

        // Selection / direct manipulation state. While a mark is being dragged, the committed
        // annotation stays in the document untouched and a transformed copy is painted instead;
        // the swap happens once, on mouse-up, so one gesture is one undo step.
        private Annotation? _selected;
        private Annotation? _editOriginal;
        private Annotation? _editPreview;
        private ResizeHandle _activeHandle = ResizeHandle.None;
        private ImgPoint _lastPoint;

        // Interactive OCR line-box overlay (screen chrome only; never rendered into Export()).
        private IReadOnlyList<OcrDetectedLine>? _ocrLines;
        private PixelRect _ocrCropOrigin;
        private bool _showOcrBoxes = true;
        private int _activeOcrLineIndex = -1;
        private int _hoverOcrLineIndex = -1;

        public AnnotationCanvas()
        {
            Focusable = true;
            ClipToBounds = true;
            Cursor = Cursors.Cross;
        }

        public BitmapSource? Image { get; private set; }
        public AnnotationDocument? Document { get; private set; }

        private CaptureTool _tool = CaptureTool.Select;

        /// <summary>
        /// The active tool. Leaving Select drops the current selection, so its handles cannot
        /// linger over the image while the user is drawing something new.
        /// </summary>
        public CaptureTool Tool
        {
            get => _tool;
            set
            {
                if (_tool == value) return;
                _tool = value;
                if (_tool != CaptureTool.Select) ClearSelection();
                if (_tool != CaptureTool.Crop) _cropPreview = default;
                Cursor = _tool == CaptureTool.Select ? Cursors.Arrow : Cursors.Cross;
                InvalidateVisual();
            }
        }

        /// <summary>The currently selected mark, or null.</summary>
        public Annotation? Selected => _selected;

        /// <summary>Raised when the selection changes, so the host can enable or disable actions.</summary>
        public event Action? SelectionChanged;
        public string ColorHex { get; set; } = "#FF453A";
        public double Thickness { get; set; } = 3;
        public RedactStyle RedactStyle { get; set; } = RedactStyle.Pixelate;
        public double TextSize { get; set; } = 20;

        /// <summary>Display scale: device-independent units per image pixel.</summary>
        public double Zoom { get; private set; } = 1;

        /// <summary>The crop rectangle currently being dragged, empty when not cropping.</summary>
        public PixelRect PendingCrop => _cropPreview;

        public event Action? DocumentChanged;

        /// <summary>Raised when the text tool is clicked, so the host can show an input box.</summary>
        public event Action<ImgPoint, Point>? TextRequested;

        /// <summary>Raised when the user clicks a highlighted OCR text line on the canvas while using Select.</summary>
        public event Action<int>? OcrLineActivated;

        public IReadOnlyList<OcrDetectedLine>? OcrLines => _ocrLines;

        public int ActiveOcrLineIndex => _activeOcrLineIndex;

        public bool ShowOcrBoxes
        {
            get => _showOcrBoxes;
            set
            {
                if (_showOcrBoxes == value) return;
                _showOcrBoxes = value;
                if (!_showOcrBoxes) _hoverOcrLineIndex = -1;
                InvalidateVisual();
            }
        }

        public void SetOcrOverlay(IReadOnlyList<OcrDetectedLine>? lines, PixelRect cropOrigin)
        {
            _ocrLines = lines;
            _ocrCropOrigin = cropOrigin;
            _activeOcrLineIndex = -1;
            _hoverOcrLineIndex = -1;
            InvalidateVisual();
        }

        public void SetActiveOcrLine(int index)
        {
            int next = _ocrLines != null && index >= 0 && index < _ocrLines.Count ? index : -1;
            if (_activeOcrLineIndex == next) return;
            _activeOcrLineIndex = next;
            InvalidateVisual();
        }

        public void Load(BitmapSource image)
        {
            Image = image;
            Document = new AnnotationDocument(new PixelRect(0, 0, image.PixelWidth, image.PixelHeight));
            _redactions.Clear();
            _preview = null;
            _cropPreview = default;
            _selected = null;
            _editOriginal = null;
            _editPreview = null;
            _activeHandle = ResizeHandle.None;
            _ocrLines = null;
            _activeOcrLineIndex = -1;
            _hoverOcrLineIndex = -1;
            InvalidateMeasure();
            InvalidateVisual();
            DocumentChanged?.Invoke();
        }

        /// <summary>
        /// The widest range the canvas will draw at, in device-independent units per image pixel.
        /// A safety net only: the range the user can reach is <see cref="EditorZoom"/>'s, 1% to
        /// 800% of screen pixels, which lies inside this one on any display scaled 50% to 1000%
        /// (1% on a 300% display is a third of a hundredth of a unit per pixel).
        /// </summary>
        private const double MinZoom = 0.001, MaxZoom = 16;

        public void SetZoom(double zoom)
        {
            if (double.IsNaN(zoom)) return;
            Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
            InvalidateMeasure();
            InvalidateVisual();
        }

        public void CommitText(ImgPoint at, string text)
        {
            if (Document == null || string.IsNullOrWhiteSpace(text)) return;
            Document.Add(new TextAnnotation(at, text.Trim(), TextSize) { ColorHex = ColorHex, Thickness = Thickness });
            Changed();
        }

        public void ApplyPendingCrop()
        {
            if (Document == null || _cropPreview.IsEmpty) return;
            Document.ApplyCrop(_cropPreview);
            _cropPreview = default;
            _ocrLines = null;
            _activeOcrLineIndex = -1;
            _hoverOcrLineIndex = -1;
            Changed();
            InvalidateMeasure();
        }

        // Undo, redo and clear can remove the very object the selection points at, so the
        // selection is dropped rather than left dangling over a mark that no longer exists.
        public void Undo() { if (Document?.Undo() == true) { ClearSelection(); Changed(); InvalidateMeasure(); } }
        public void Redo() { if (Document?.Redo() == true) { ClearSelection(); Changed(); InvalidateMeasure(); } }
        public void ClearAll() { Document?.Clear(); ClearSelection(); Changed(); }

        public void ResetCrop()
        {
            Document?.ResetCrop();
            _cropPreview = default;
            _ocrLines = null;
            _activeOcrLineIndex = -1;
            _hoverOcrLineIndex = -1;
            Changed();
            InvalidateMeasure();
        }

        private void Changed()
        {
            InvalidateVisual();
            DocumentChanged?.Invoke();
        }

        // ----- Layout ------------------------------------------------------------------------

        protected override Size MeasureOverride(Size availableSize)
        {
            if (Document == null) return new Size(0, 0);
            var crop = Document.Crop;
            return new Size(crop.Width * Zoom, crop.Height * Zoom);
        }

        /// <summary>Mouse position (DIP) to a point in the ORIGINAL image's pixel space.</summary>
        private ImgPoint ToImage(Point p)
        {
            var crop = Document?.Crop ?? default;
            return new ImgPoint(p.X / Zoom + crop.X, p.Y / Zoom + crop.Y);
        }

        // ----- Input -------------------------------------------------------------------------

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Document == null || Image == null) { base.OnMouseLeftButtonDown(e); return; }
            Focus();
            var at = ToImage(e.GetPosition(this));

            if (Tool == CaptureTool.Select)
            {
                BeginSelectGesture(at);
                CaptureMouse();
                base.OnMouseLeftButtonDown(e);
                return;
            }

            switch (Tool)
            {
                case CaptureTool.Text:
                    TextRequested?.Invoke(at, e.GetPosition(this));
                    break;

                case CaptureTool.Step:
                    Document.Add(new StepAnnotation(at, Document.NextStepNumber, Math.Max(11, Thickness * 4.5))
                    { ColorHex = ColorHex, Thickness = Thickness });
                    Changed();
                    break;

                case CaptureTool.Pen:
                case CaptureTool.Highlighter:
                    _stroke = new List<ImgPoint> { at };
                    _dragging = true;
                    CaptureMouse();
                    break;

                default:
                    _dragStart = at;
                    _dragging = true;
                    CaptureMouse();
                    break;
            }
            base.OnMouseLeftButtonDown(e);
        }

        /// <summary>
        /// Starts a select-tool gesture: grab a handle of the already-selected mark, otherwise
        /// pick whatever is under the pointer, otherwise clear the selection.
        ///
        /// <para>
        /// Handles are tested first and against the CURRENT selection only. A corner handle sits
        /// on the mark's edge, so hit-testing marks first would always win and resizing would be
        /// impossible.
        /// </para>
        /// </summary>
        private void BeginSelectGesture(ImgPoint at)
        {
            _lastPoint = at;
            _activeHandle = ResizeHandle.None;
            _editOriginal = null;
            _editPreview = null;

            if (_selected != null)
            {
                var handle = AnnotationGeometry.HandleAt(_selected, at.X, at.Y, GripInImagePixels);
                if (handle != ResizeHandle.None)
                {
                    _activeHandle = handle;
                    _editOriginal = _selected;
                    _editPreview = _selected;
                    _dragging = true;
                    return;
                }
            }

            var hit = AnnotationGeometry.TopMost(Document!.Items, at.X, at.Y, ToleranceInImagePixels);
            SetSelection(hit);

            if (hit != null)
            {
                _editOriginal = hit;
                _editPreview = hit;
                _dragging = true;
            }
            else if (_showOcrBoxes)
            {
                int ocrIdx = HitTestOcrLine(at);
                if (ocrIdx >= 0)
                {
                    _activeOcrLineIndex = ocrIdx;
                    OcrLineActivated?.Invoke(ocrIdx);
                }
            }
            InvalidateVisual();
        }

        private int HitTestOcrLine(ImgPoint at)
        {
            if (_ocrLines == null || _ocrLines.Count == 0) return -1;
            for (int i = 0; i < _ocrLines.Count; i++)
            {
                var b = _ocrLines[i].Bounds;
                double left = _ocrCropOrigin.X + b.X - 2;
                double top = _ocrCropOrigin.Y + b.Y - 2;
                if (at.X >= left && at.X <= left + b.Width + 4 &&
                    at.Y >= top && at.Y <= top + b.Height + 4)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>Hit slack in image pixels, so the grab area stays constant on screen at any zoom.</summary>
        private double ToleranceInImagePixels => AnnotationGeometry.DefaultTolerance / Math.Max(MinZoom, Zoom);

        private double GripInImagePixels => 6 / Math.Max(MinZoom, Zoom);

        private void SetSelection(Annotation? annotation)
        {
            if (ReferenceEquals(_selected, annotation)) return;
            _selected = annotation;
            SelectionChanged?.Invoke();
        }

        public void ClearSelection()
        {
            if (_selected == null) return;
            _selected = null;
            _editOriginal = null;
            _editPreview = null;
            _activeHandle = ResizeHandle.None;
            SelectionChanged?.Invoke();
            InvalidateVisual();
        }

        /// <summary>Removes the selected mark. One undo step.</summary>
        public bool DeleteSelected()
        {
            if (Document == null || _selected == null) return false;
            bool removed = Document.Remove(_selected);
            ClearSelection();
            if (removed) Changed();
            return removed;
        }

        /// <summary>Moves the selected mark by whole image pixels (arrow keys).</summary>
        public bool NudgeSelected(double dx, double dy)
        {
            if (Document == null || _selected == null) return false;
            var moved = AnnotationGeometry.Translate(_selected, dx, dy);
            if (!Document.Replace(_selected, moved)) return false;
            SetSelection(moved);
            Changed();
            return true;
        }

        internal void SelectAnnotation(Annotation? annotation) => SetSelection(annotation);

        internal void SetCropPreviewForTest(PixelRect crop) => _cropPreview = crop;

        /// <summary>Applies a colour, thickness, or redaction style change to the currently selected mark.</summary>
        public bool ApplyStyleToSelected(string? colorHex = null, double? thickness = null, RedactStyle? redactStyle = null)
        {
            if (Document == null || _selected == null) return false;
            string nextColor = colorHex ?? _selected.ColorHex;
            double nextThickness = thickness ?? _selected.Thickness;
            Annotation updated = _selected switch
            {
                RedactAnnotation r => r with
                {
                    ColorHex = nextColor,
                    Thickness = nextThickness,
                    Style = redactStyle ?? r.Style,
                    Strength = Math.Max(6, (int)Math.Round(nextThickness * 4)),
                },
                StepAnnotation s => s with
                {
                    ColorHex = nextColor,
                    Thickness = nextThickness,
                    Radius = Math.Max(11, nextThickness * 4.5),
                },
                _ => _selected with
                {
                    ColorHex = nextColor,
                    Thickness = nextThickness,
                },
            };
            if (updated.Equals(_selected)) return false;
            if (!Document.Replace(_selected, updated)) return false;
            SetSelection(updated);
            Changed();
            return true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var here = ToImage(e.GetPosition(this));

            if (Tool == CaptureTool.Select)
            {
                if (_dragging && _editOriginal != null)
                {
                    double dx = here.X - _lastPoint.X;
                    double dy = here.Y - _lastPoint.Y;
                    _editPreview = _activeHandle == ResizeHandle.None
                        ? AnnotationGeometry.Translate(_editPreview ?? _editOriginal, dx, dy)
                        : AnnotationGeometry.Resize(_editPreview ?? _editOriginal, _activeHandle, dx, dy);
                    _lastPoint = here;
                    InvalidateVisual();
                }
                else
                {
                    UpdateHoverCursor(here);
                }
                base.OnMouseMove(e);
                return;
            }

            if (!_dragging || Document == null) { base.OnMouseMove(e); return; }
            var at = here;

            if (_stroke != null)
            {
                _stroke.Add(at);
                _preview = new StrokeAnnotation(new List<ImgPoint>(_stroke), Tool == CaptureTool.Highlighter)
                { ColorHex = ColorHex, Thickness = Thickness };
            }
            else if (Tool == CaptureTool.Crop)
            {
                _cropPreview = PixelRect.FromPoints(
                    (int)Math.Round(_dragStart.X), (int)Math.Round(_dragStart.Y),
                    (int)Math.Round(at.X), (int)Math.Round(at.Y));
            }
            else
            {
                _preview = BuildShape(_dragStart, at);
            }

            InvalidateVisual();
            base.OnMouseMove(e);
        }

        /// <summary>Shows what a click would do: a resize arrow over a handle, a move cursor over a mark.</summary>
        private void UpdateHoverCursor(ImgPoint at)
        {
            if (Document == null) { Cursor = Cursors.Arrow; return; }

            if (_selected != null)
            {
                var handle = AnnotationGeometry.HandleAt(_selected, at.X, at.Y, GripInImagePixels);
                if (handle != ResizeHandle.None)
                {
                    Cursor = handle switch
                    {
                        ResizeHandle.Left or ResizeHandle.Right => Cursors.SizeWE,
                        ResizeHandle.Top or ResizeHandle.Bottom => Cursors.SizeNS,
                        ResizeHandle.TopLeft or ResizeHandle.BottomRight => Cursors.SizeNWSE,
                        _ => Cursors.SizeNESW,
                    };
                    return;
                }
            }

            if (AnnotationGeometry.TopMost(Document.Items, at.X, at.Y, ToleranceInImagePixels) != null)
            {
                if (_hoverOcrLineIndex != -1) { _hoverOcrLineIndex = -1; InvalidateVisual(); }
                Cursor = Cursors.SizeAll;
                return;
            }

            int hoverOcr = _showOcrBoxes ? HitTestOcrLine(at) : -1;
            if (hoverOcr != _hoverOcrLineIndex)
            {
                _hoverOcrLineIndex = hoverOcr;
                InvalidateVisual();
            }
            Cursor = hoverOcr >= 0 ? Cursors.Hand : Cursors.Arrow;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (Tool == CaptureTool.Select)
            {
                _dragging = false;
                ReleaseMouseCapture();

                // Commit the whole gesture as a single edit, and only when something moved.
                if (_editOriginal != null && _editPreview != null && !_editOriginal.Equals(_editPreview))
                {
                    if (Document?.Replace(_editOriginal, _editPreview) == true)
                    {
                        SetSelection(_editPreview);
                        Changed();
                    }
                }

                _editOriginal = null;
                _editPreview = null;
                _activeHandle = ResizeHandle.None;
                InvalidateVisual();
                base.OnMouseLeftButtonUp(e);
                return;
            }

            if (!_dragging || Document == null) { base.OnMouseLeftButtonUp(e); return; }
            _dragging = false;
            ReleaseMouseCapture();

            if (_stroke != null)
            {
                if (_stroke.Count > 0)
                    Document.Add(new StrokeAnnotation(_stroke, Tool == CaptureTool.Highlighter)
                    { ColorHex = ColorHex, Thickness = Thickness });
                _stroke = null;
                _preview = null;
                Changed();
            }
            else if (Tool == CaptureTool.Crop)
            {
                // The crop is left pending so the user can confirm it from the toolbar.
                InvalidateVisual();
            }
            else if (_preview != null)
            {
                // Discard accidental click-sized shapes.
                if (IsMeaningful(_preview)) Document.Add(_preview);
                _preview = null;
                Changed();
            }

            base.OnMouseLeftButtonUp(e);
        }

        private static bool IsMeaningful(Annotation a) => a switch
        {
            ShapeAnnotation s => Math.Abs(s.End.X - s.Start.X) > 2 || Math.Abs(s.End.Y - s.Start.Y) > 2,
            RedactAnnotation r => Math.Abs(r.End.X - r.Start.X) > 2 && Math.Abs(r.End.Y - r.Start.Y) > 2,
            _ => true,
        };

        private Annotation BuildShape(ImgPoint from, ImgPoint to)
        {
            if (Tool == CaptureTool.Redact)
                return new RedactAnnotation(from, to, RedactStyle)
                { ColorHex = ColorHex, Thickness = Thickness, Strength = Math.Max(6, Thickness * 4) };

            var shape = Tool switch
            {
                CaptureTool.Rectangle => CaptureTool.Rectangle,
                CaptureTool.Ellipse => CaptureTool.Ellipse,
                CaptureTool.Line => CaptureTool.Line,
                _ => CaptureTool.Arrow,
            };
            return new ShapeAnnotation(shape, from, to) { ColorHex = ColorHex, Thickness = Thickness };
        }

        // ----- Rendering ---------------------------------------------------------------------

        protected override void OnRender(DrawingContext dc)
        {
            if (Image == null || Document == null) return;
            var crop = Document.Crop;
            if (crop.IsEmpty) return;

            dc.PushClip(new RectangleGeometry(new Rect(0, 0, crop.Width * Zoom, crop.Height * Zoom)));
            dc.PushTransform(new ScaleTransform(Zoom, Zoom));
            dc.PushTransform(new TranslateTransform(-crop.X, -crop.Y));

            dc.DrawImage(Image, new Rect(0, 0, Image.PixelWidth, Image.PixelHeight));

            // While dragging, the committed mark is hidden and its transformed copy drawn in its
            // place, so the document is only written once — when the gesture ends.
            IReadOnlyList<Annotation> items = Document.Items;
            if (_editOriginal != null && _editPreview != null)
            {
                var live = new List<Annotation>(Document.Items.Count);
                foreach (var a in Document.Items)
                    live.Add(ReferenceEquals(a, _editOriginal) ? _editPreview : a);
                items = live;
            }

            AnnotationRenderer.Render(dc, Image, items, _preview, _redactions);

            if (_showOcrBoxes && _ocrLines is { Count: > 0 }) DrawOcrBoxes(dc);

            var chrome = _editPreview ?? _selected;
            if (chrome != null && Tool == CaptureTool.Select) DrawSelectionChrome(dc, chrome);

            if (!_cropPreview.IsEmpty) DrawCropPreview(dc);

            dc.Pop();
            dc.Pop();
            dc.Pop();
        }

        private void DrawOcrBoxes(DrawingContext dc)
        {
            if (_ocrLines == null) return;
            double z = Math.Max(MinZoom, Zoom);

            var normalFill = new SolidColorBrush(Color.FromArgb(0x20, 0x3F, 0xD2, 0xE4));
            normalFill.Freeze();
            var normalPen = new Pen(new SolidColorBrush(Color.FromArgb(0x78, 0x3F, 0xD2, 0xE4)), 1.0 / z);
            normalPen.Freeze();

            var activeFill = new SolidColorBrush(Color.FromArgb(0x40, 0x3F, 0xD2, 0xE4));
            activeFill.Freeze();
            var activePen = new Pen(new SolidColorBrush(Color.FromRgb(0x3F, 0xD2, 0xE4)), 1.6 / z);
            activePen.Freeze();

            double pad = 2.0 / z;
            double radius = 3.0 / z;
            for (int i = 0; i < _ocrLines.Count; i++)
            {
                var b = _ocrLines[i].Bounds;
                bool highlighted = i == _activeOcrLineIndex || i == _hoverOcrLineIndex;
                var rect = new Rect(
                    _ocrCropOrigin.X + b.X - pad,
                    _ocrCropOrigin.Y + b.Y - pad,
                    b.Width + pad * 2,
                    b.Height + pad * 2);
                dc.DrawRoundedRectangle(highlighted ? activeFill : normalFill, highlighted ? activePen : normalPen, rect, radius, radius);
            }
        }

        /// <summary>
        /// The dashed outline and grab handles around the selected mark. Every dimension is
        /// divided by the zoom so the chrome keeps a constant on-screen size — at 25% zoom an
        /// unscaled handle would be a quarter of its intended size and impossible to grab.
        /// </summary>
        private void DrawSelectionChrome(DrawingContext dc, Annotation annotation)
        {
            double z = Math.Max(MinZoom, Zoom);
            var b = AnnotationGeometry.BoundsOf(annotation);

            var outline = new Pen(new SolidColorBrush(Color.FromRgb(0x3F, 0xD2, 0xE4)), 1.2 / z)
            {
                DashStyle = new DashStyle(new double[] { 4, 3 }, 0),
            };
            outline.Freeze();

            double pad = 3 / z;
            dc.DrawRectangle(null, outline,
                new Rect(b.Left - pad, b.Top - pad, b.Width + pad * 2, b.Height + pad * 2));

            var fill = Brushes.White;
            var edge = new Pen(new SolidColorBrush(Color.FromRgb(0x3F, 0xD2, 0xE4)), 1 / z);
            edge.Freeze();

            double r = 4 / z;
            foreach (var pair in AnnotationGeometry.HandlesFor(annotation))
            {
                dc.DrawRectangle(fill, edge,
                    new Rect(pair.At.X - r, pair.At.Y - r, r * 2, r * 2));
            }
        }

        /// <summary>Dims everything the pending crop would discard, so the result is obvious.</summary>
        private void DrawCropPreview(DrawingContext dc)
        {
            var full = Document!.Crop;
            var keep = new Rect(_cropPreview.X, _cropPreview.Y, _cropPreview.Width, _cropPreview.Height);
            var dim = new SolidColorBrush(Color.FromArgb(0x99, 0x08, 0x08, 0x0C));
            dim.Freeze();

            dc.DrawRectangle(dim, null, new Rect(full.X, full.Y, full.Width, keep.Top - full.Y));
            dc.DrawRectangle(dim, null, new Rect(full.X, keep.Bottom, full.Width, full.Bottom - keep.Bottom));
            dc.DrawRectangle(dim, null, new Rect(full.X, keep.Top, keep.Left - full.X, keep.Height));
            dc.DrawRectangle(dim, null, new Rect(keep.Right, keep.Top, full.Right - keep.Right, keep.Height));

            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x3F, 0xD2, 0xE4)), 1.5 / Zoom);
            pen.Freeze();
            dc.DrawRectangle(null, pen, keep);
        }

        /// <summary>
        /// Renders the finished image at native resolution: the crop region, its annotations,
        /// and nothing else — no zoom, no crop-preview dimming, no selection chrome.
        /// </summary>
        public BitmapSource? Export()
        {
            if (Image == null || Document == null) return null;
            var crop = Document.Crop;
            if (crop.IsEmpty) return null;

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.PushTransform(new TranslateTransform(-crop.X, -crop.Y));
                dc.DrawImage(Image, new Rect(0, 0, Image.PixelWidth, Image.PixelHeight));
                AnnotationRenderer.Render(dc, Image, Document.Items, null, _redactions);
                dc.Pop();
            }

            var rtb = new RenderTargetBitmap(crop.Width, crop.Height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
    }
}
