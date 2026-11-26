using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
//XAML 里有个 Name="Canvas" 的元素，同名成员会把 Canvas 类型遮住，所以跟别的文件一样用别名
using WpfCanvas = System.Windows.Controls.Canvas;
//取背景色要抓屏幕，用 System.Drawing 的这几个类型；别让它们的 Point/Size/Color 跟 WPF 的混起来
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingCopyPixelOperation = System.Drawing.CopyPixelOperation;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;
using DrawingSize = System.Drawing.Size;

namespace InkCanvasPlus
{
    /// <summary>
    /// 几何尺具的共享部分：尺寸常量、刻度取色（按背景抓屏反色）、工具栏入口与事件路由、坐标与夹取的静态助手。
    ///
    /// 尺具本身是实例对象（一把尺具一份自己的视觉树和状态），见 MainWindow.GeometryToolInstances.cs。
    /// 这里以前挂着“每样尺具只有一把”的单例：状态字段 + 按元素名写死的约 40 个处理器，
    /// 现在处理器都搬到实例上去了，只剩这些谁都用得着的部分。
    /// </summary>
    public partial class MainWindow
    {
        // ---- 尺具的尺寸与手感。只有这一份定义，实例类从这里取 ----

        //直尺：下限保留（太短了没法用），上限取消（老师要能一直拉长）
        private const double GeometryRulerMinWidth = 360;
        private const double GeometryRulerDefaultWidth = 560;
        private const double GeometryRulerHeight = 120;
        //刻度画布的左/右边距，也就是原来 XAML 里 Grid 的第一、三列宽，合起来 74
        private const double GeometryRulerTickLeftInset = 40;
        private const double GeometryRulerTickRightInset = 34;
        //尺身中段可以拖动、可以贴着边画线的范围（左右各让开一个把手）
        private const double GeometryRulerDragLeftInset = 44;
        private const double GeometryRulerDragRightInset = 36;

        //三角尺：直角边同样只保留下限
        private const double GeometryTriangleMinLeg = 90;
        private const double GeometryTriangleDefaultLegX = 250;
        private const double GeometryTriangleDefaultLegY = 170;
        private const double GeometryTrianglePivotLocal = 20;
        private const double GeometryTriangleTickStartOffset = 25;
        private const double GeometryTriangleTickEndInset = 50;

        //量角器：半径上下限都保留（老师只提了直尺和三角尺）
        private const double GeometryProtractorMinRadius = 110;
        private const double GeometryProtractorMaxRadius = 360;
        private const double GeometryProtractorDefaultRadius = 160;
        private const double GeometryProtractorPadding = 22;
        private const double GeometryProtractorCloseButtonDrop = 44;

        //刻度按可见区裁剪时两头各多留一点，免得边缘那几根因为取整被切掉
        private const double GeometryTickCullMargin = 32;
        //兜底：一次最多画这么多根刻度，防止裁剪万一算错时被一把超长尺子卡死界面。
        //这个数必须比"最宽的窗口看得见的那一段有多少根"还大（10px 一根：8K 屏一屏也才 768 根）。
        //小于可见刻度数时它是从区间开头截断的，砍掉的恰好是可见区靠右的那一段 ——
        //表现就是"有一段刻度和数值都不显示，上下线和中线却还在"。取 2000（两万像素）留足余量
        private const int GeometryTickMaxPerDraw = 2000;

        // ---- 刻度按背景反色的取色参数。取色就是量尺具四周那圈屏幕像素的亮度 ----

        //探测点离尺身边缘多远（屏幕像素）。太近会碰到尺身边框那根线，太远采到的就不一定是
        //尺身底下的东西了（比如贴着照片边缘时）
        private const double GeometryTickProbeOffset = 12;
        //每个探测点取多大一块再平均（像素）：单像素太容易被一根线、一个抗锯齿边缘带偏
        private const int GeometryTickProbeTile = 5;
        //一次取样最多量尺具多长的一段（像素）。尺子可以拉得比屏幕还长，可抓屏用的位图是
        //"把这组探测点圈起来"那么大 —— 不封顶的话一把斜着放的长尺子会一次抓出十几兆的位图
        private const double GeometryTickProbeSpan = 420;
        //连续拖动时两次取样的最小间隔。每帧抓屏没必要，颜色也不是每帧都变；
        //抓一次要等一个垂直同步（十几毫秒），虽然放在后台线程，也别太密
        private const double GeometryTickProbeIntervalMs = 250;
        //没人碰尺具时也要隔一阵复查一次：展台照片挪过来、PPT 停在别的底色上，背景都可能变。
        //抓一次要等一个垂直同步，虽然放在后台线程，也别太密
        private const double GeometryTickProbeIdleIntervalMs = 1500;
        //黑白板/主题切换之后，等这一帧真的画出来再取一次样（那一刻屏幕还停在上一种背景）
        private const double GeometryTickProbeResampleDelayMs = 80;
        //背景亮度（0 黑 … 255 白）超过这个值就用深色刻度，否则用浅色
        private const double GeometryTickBrightnessThreshold = 128;
        //迟滞：亮度在分界线附近晃动时不换色，免得刻度在深/浅之间一闪一闪
        private const double GeometryTickHysteresis = 16;
        //抓屏连着失败这么多次就先歇一会儿，别每轮取样都去撞一次
        private const int GeometryTickProbeFailureLimit = 3;
        private const double GeometryTickProbeFailureCooldownMs = 5000;

        //尺具之间的层级：从 21 起（覆盖层自己是 20），新开的、刚碰过的排在上面
        private const int GeometryToolZIndexBase = 21;
        //量角器的定点标记单独一层，压在尺具下面、墨迹上面（和以前每个点设 19 是一回事）
        private const int GeometryProtractorMarkZIndex = 19;
        //连点工具栏时同类实例错开落位的步长，绕满一圈回到原位
        private const double GeometryToolCascadeStep = 28;
        private const int GeometryToolCascadeWrap = 6;
        //鼠标离尺边多近才算“要贴着边画线”
        private const double GeometryAssistTolerance = 18;

        //尺具/照片比可见区还大的时候（尺子能拉得比屏幕还长、照片能放得比屏幕还大），
        //至少留这么宽的一段仍然搭在可见区里：任意一端都能被拖进屏幕、把柄够得着，
        //又不会整块丢到屏幕外找不回来。见 ClampAxisKeepingVisible
        private const double OversizedMinVisibleSpan = 140;

        private enum GeometryTriangleEdgeType { AB, AC, BC }

        private struct GeometryTriangleProjection
        {
            public GeometryTriangleEdgeType Edge;
            public double Param;
            public double Distance;

            public GeometryTriangleProjection(GeometryTriangleEdgeType edge, double param, double distance)
            {
                Edge = edge;
                Param = param;
                Distance = distance;
            }
        }

        //助画时那条预览线（还没松手的那条）。全局只有一条，谁在助画谁负责收尾
        private StrokeCollection _geometryPreviewStrokes;

        //抓屏取色连着失败了几次、冷却到什么时候（见 TryCaptureScreenBrightness）
        private int geometryTickProbeFailures;
        private DateTime geometryTickProbeCooldownUntilUtc = DateTime.MinValue;
        //正在按“切换前那一帧”重画刻度，这期间别取样：不然会先闪一下旧背景的颜色
        private bool suspendGeometryTickSampling;
        //没人碰尺具时的背景复查计时器
        private DispatcherTimer geometryTickPaletteTimer;
        //黑白板切换后补一次取样的标记，别排好几次
        private bool geometryTickResampleScheduled;

        private void InitializeGeometryTools()
        {
            Panel.SetZIndex(GeometryToolsOverlayCanvas, 20);
        }

        /// <summary>
        /// 黑板显示着的时候，它的底色就是尺具底下那层背景，取它比抓屏还准、还及时。
        /// 没显示（屏幕模式，底下是桌面/PPT）就返回 false。
        /// </summary>
        private bool TryGetBoardBackdropBrightness(out double brightness)
        {
            var cover = GridBackgroundCover.Background as SolidColorBrush;
            if (GridBackgroundCover.IsVisible && cover != null)
            {
                brightness = GetColorBrightness(cover.Color);
                return true;
            }
            brightness = 0;
            return false;
        }

        /// <summary>
        /// 在后台线程抓一次屏，算出这组屏幕点的平均亮度（0 黑 … 255 白）。抓不到屏（远程桌面、
        /// 锁屏、显卡驱动不认这项操作……）返回 false。
        ///
        /// 为什么一下子把整组点都抓下来：BitBlt 要等一个垂直同步，一次十几毫秒、跟抓多大无关
        /// （实测 5×5 和 600×200 都是一个帧的时间）。逐点各抓一次的话三十几个点就是一秒。
        ///
        /// 只量尺具四周那圈、不量尺身底下的像素，是因为尺身自己那层半透明底会把背景提亮：
        /// 直接量尺身底下，黑板上垫一张白纸也会被量成“偏黑”，刻度就还是浅色的，照样看不清。
        /// </summary>
        private static bool TryCaptureScreenBrightness(IList<Point> screenPoints, out double brightness)
        {
            brightness = 0;
            if (screenPoints == null || screenPoints.Count == 0) return false;

            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            var tileSize = GeometryTickProbeTile;
            var half = tileSize / 2;

            //先把所有探测点圈进一个矩形
            var minX = double.MaxValue;
            var minY = double.MaxValue;
            var maxX = double.MinValue;
            var maxY = double.MinValue;
            foreach (var point in screenPoints)
            {
                if (point.X < minX) minX = point.X;
                if (point.Y < minY) minY = point.Y;
                if (point.X > maxX) maxX = point.X;
                if (point.Y > maxY) maxY = point.Y;
            }

            //贴边时把抓取范围夹进屏幕，落在外面那几个探测点跳过
            var captureLeft = Math.Max((int)Math.Floor(minX) - half, screen.Left);
            var captureTop = Math.Max((int)Math.Floor(minY) - half, screen.Top);
            var captureRight = Math.Min((int)Math.Ceiling(maxX) + half + 1, screen.Right);
            var captureBottom = Math.Min((int)Math.Ceiling(maxY) + half + 1, screen.Bottom);
            var captureWidth = captureRight - captureLeft;
            var captureHeight = captureBottom - captureTop;
            if (captureWidth <= 0 || captureHeight <= 0) return false;

            double sum = 0;
            var sampled = 0;
            try
            {
                using (var bitmap = new DrawingBitmap(captureWidth, captureHeight, DrawingPixelFormat.Format32bppArgb))
                using (var graphics = DrawingGraphics.FromImage(bitmap))
                {
                    graphics.CopyFromScreen(captureLeft, captureTop, 0, 0,
                        new DrawingSize(captureWidth, captureHeight), DrawingCopyPixelOperation.SourceCopy);
                    foreach (var point in screenPoints)
                    {
                        var x = (int)Math.Round(point.X) - half - captureLeft;
                        var y = (int)Math.Round(point.Y) - half - captureTop;
                        if (x < 0 || y < 0 || x + tileSize > captureWidth || y + tileSize > captureHeight) continue;

                        for (var dy = 0; dy < tileSize; dy++)
                        {
                            for (var dx = 0; dx < tileSize; dx++)
                            {
                                var color = bitmap.GetPixel(x + dx, y + dy);
                                sum += (0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B);
                                sampled++;
                            }
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            //一个点都没采到也算失败：可能是窗口挪到了屏幕外，也可能是坐标和屏幕对不上
            if (sampled == 0) return false;
            brightness = sum / sampled;
            return true;
        }

        /// <summary>
        /// 同步抓一次屏（调用方就在 UI 线程上，并且知道这一下要等十几毫秒）。
        /// 新建尺具时用它，好让第一帧就是对的颜色。
        /// </summary>
        private bool TryCaptureToolBackgroundBrightness(IList<Point> screenPoints, out double brightness)
        {
            var captured = TryCaptureScreenBrightness(screenPoints, out brightness);
            if (captured) geometryTickProbeFailures = 0;
            else RegisterGeometryTickProbeFailure();
            return captured;
        }

        /// <summary>
        /// 抓屏取色。抓屏要等一个垂直同步（十几毫秒），所以丢到后台线程去做，
        /// 抓到以后再回 UI 线程回调 —— 书写、拖尺子一秒也不能卡。
        /// </summary>
        private void RequestToolBackgroundBrightness(List<Point> screenPoints, Action<bool, double> onCompleted)
        {
            if (screenPoints == null || screenPoints.Count == 0 ||
                DateTime.UtcNow < geometryTickProbeCooldownUntilUtc)
            {
                //抓不了也照样回调，调用方不用区分同步/异步
                try
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => onCompleted(false, 0)));
                }
                catch
                {
                    //窗口已经在关了
                }
                return;
            }

            var points = screenPoints;
            System.Threading.ThreadPool.QueueUserWorkItem(state =>
            {
                double capturedBrightness;
                var captured = TryCaptureScreenBrightness(points, out capturedBrightness);
                try
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        if (captured) geometryTickProbeFailures = 0;
                        else RegisterGeometryTickProbeFailure();
                        onCompleted(captured, capturedBrightness);
                    }));
                }
                catch
                {
                    //窗口已经在关了，调度器不再收活；这一次取样丢掉就是了
                }
            });
        }

        /// <summary>抓屏失败记一笔；连着失败就先冷却一阵，这期间直接走退路。</summary>
        private void RegisterGeometryTickProbeFailure()
        {
            geometryTickProbeFailures++;
            if (geometryTickProbeFailures >= GeometryTickProbeFailureLimit)
            {
                geometryTickProbeFailures = 0;
                geometryTickProbeCooldownUntilUtc = DateTime.UtcNow.AddMilliseconds(GeometryTickProbeFailureCooldownMs);
            }
        }

        /// <summary>
        /// 一个像素都拿不到时按黑白板设置猜一个初值。只用在尺具刚造出来、还没挂到窗口上的那一遍，
        /// 以及第一次取色就抓屏失败的时候 —— 已经有颜色以后再猜，只会把本来对的颜色猜坏。
        /// </summary>
        private bool TryGetFallbackBackgroundBrightness(out double brightness)
        {
            brightness = Settings.Canvas.UsingWhiteboard ? 255.0 : 0.0;
            return true;
        }

        /// <summary>人眼感亮度。系数就是 BT.709 那一组。</summary>
        private static double GetColorBrightness(Color color)
        {
            return (0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B);
        }

        /// <summary>
        /// 让所有开着的尺具重新按实际背景取一次色。没人碰尺具时由计时器定时调，所以 PPT 翻页、
        /// 展台照片挪过来、黑板切黑白之后，不用等老师去摸尺子，刻度自己就会反色。
        /// 取样在后台做，颜色真变了才重画刻度（见 GeometryToolInstance.OnTickPaletteSampled）。
        /// </summary>
        private void RefreshAllGeometryTickPalettes()
        {
            if (_geometryToolInstances.Count == 0) return;
            //画布收起、窗口最小化的时候屏幕上是别的东西，那不是尺子的背景
            if (!IsLoaded || !IsVisible || WindowState == WindowState.Minimized) return;
            if (inkCanvas.Visibility != Visibility.Visible) return;

            foreach (var instance in _geometryToolInstances.ToArray()) instance.RefreshTickPalette(true);
        }

        /// <summary>开着尺具的时候让背景复查计时器跑着，全关掉就停。</summary>
        private void UpdateGeometryTickPaletteWatcher()
        {
            if (_geometryToolInstances.Count == 0)
            {
                if (geometryTickPaletteTimer != null) geometryTickPaletteTimer.Stop();
                return;
            }

            if (geometryTickPaletteTimer == null)
            {
                //Background：别跟输入和出画抢时间，晚个几毫秒老师看不出来
                geometryTickPaletteTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(GeometryTickProbeIdleIntervalMs),
                };
                geometryTickPaletteTimer.Tick += (sender, e) => RefreshAllGeometryTickPalettes();
            }
            if (!geometryTickPaletteTimer.IsEnabled) geometryTickPaletteTimer.Start();
        }

        /// <summary>
        /// 等这一帧画出来以后补取一次样。黑白板切换、进出屏幕模式、PPT 翻页之后，底色刚改、
        /// 屏幕上还是旧的一帧，当场抓屏会抓到上一种背景，所以等一会儿再量。
        /// </summary>
        private void ScheduleGeometryTickResample(double delayMs = GeometryTickProbeResampleDelayMs)
        {
            if (geometryTickResampleScheduled || _geometryToolInstances.Count == 0) return;
            geometryTickResampleScheduled = true;
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(delayMs),
            };
            timer.Tick += (sender, e) =>
            {
                timer.Stop();
                geometryTickResampleScheduled = false;
                RefreshAllGeometryTickPalettes();
            };
            timer.Start();
        }

        /// <summary>
        /// 黑板/白板切换、主题切换、进出屏幕模式后，所有开着的尺具都重画一遍刻度并重新取色。
        /// 刻意分两步：先用现在的颜色重画（此刻屏幕还没重画，取样会取到旧底色），
        /// 等这一帧画出来之后再按实际背景复核一次。
        /// </summary>
        private void RefreshGeometryToolTheme()
        {
            suspendGeometryTickSampling = true;
            try
            {
                foreach (var instance in _geometryToolInstances) instance.RebuildTicks();
            }
            finally
            {
                suspendGeometryTickSampling = false;
            }
            ScheduleGeometryTickResample();
        }

        /// <summary>是不是正在按切换前那一帧重画刻度（这期间不许取样）。</summary>
        private bool IsGeometryTickSamplingSuspended { get { return suspendGeometryTickSampling; } }

        private void GeometryToolsButton_MouseUp(object sender, MouseButtonEventArgs e)
        {
            BorderClearInDelete.Visibility = Visibility.Collapsed;
            BorderTools.Visibility = Visibility.Collapsed;
            BorderDrawShape.Visibility = Visibility.Collapsed;
            BorderGeometryTools.Visibility = BorderGeometryTools.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            e.Handled = true;
        }

        //点一次就新建一把，不再“有就显示、再点就收起”：画平行线这类场景需要同时摆好几把
        private void RulerToolItem_MouseUp(object sender, MouseButtonEventArgs e)
        {
            BorderGeometryTools.Visibility = Visibility.Collapsed;
            CreateGeometryTool(GeometryToolKind.Ruler);
            e.Handled = true;
        }

        private void TriangleToolItem_MouseUp(object sender, MouseButtonEventArgs e)
        {
            BorderGeometryTools.Visibility = Visibility.Collapsed;
            CreateGeometryTool(GeometryToolKind.Triangle);
            e.Handled = true;
        }

        private void ProtractorToolItem_MouseUp(object sender, MouseButtonEventArgs e)
        {
            BorderGeometryTools.Visibility = Visibility.Collapsed;
            CreateGeometryTool(GeometryToolKind.Protractor);
            e.Handled = true;
        }

        //尺具的助画走的是墨迹画布上的鼠标事件（按下时把捕获交给 inkCanvas），
        //这三个是它在墨迹画布那条链上的入口
        private bool GeometryToolsInkCanvasMouseDown(MouseButtonEventArgs e)
        {
            return TryBeginGeometryAssist(e.GetPosition(inkCanvas), null);
        }

        private bool GeometryToolsInkCanvasMouseMove(MouseEventArgs e)
        {
            if (_assistInstance == null) return false;

            //松手事件丢在窗口外时就走不到 MouseUp，这里顺手收个尾：
            //不然后面每次移动都会被当成“还在助画”吃掉，等于写不上字了
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndGeometryAssist(_assistInstance, true);
                return true;
            }

            _assistInstance.UpdateAssistPreview(e.GetPosition(inkCanvas));
            return true;
        }

        private bool GeometryToolsInkCanvasMouseUp(MouseButtonEventArgs e)
        {
            if (_assistInstance == null) return false;
            EndGeometryAssist(_assistInstance, true);
            return true;
        }

        private bool IsGeometryDrawingAvailable()
        {
            return inkCanvas.Visibility == Visibility.Visible && inkCanvas.EditingMode == InkCanvasEditingMode.Ink && drawingShapeMode == 0;
        }

        //尺具挂在覆盖层上，墨迹挂在 inkCanvas 上，两层在黑板里是同一套坐标（同原点、同位移），
        //所以这两个换算只是写法上分清楚“这个点该按谁的坐标系算”，数值是一样的
        private Point OverlayPointFrom(MouseEventArgs e)
        {
            return e.GetPosition(GeometryToolsOverlayCanvas);
        }

        private Point InkPointFrom(MouseEventArgs e)
        {
            return e.GetPosition(inkCanvas);
        }

        private StrokeCollection CreateLineStrokeCollection(Point start, Point end)
        {
            var attrs = inkCanvas.DefaultDrawingAttributes.Clone();
            attrs.IgnorePressure = true;
            attrs.FitToCurve = false;
            var points = new StylusPointCollection { new StylusPoint(start.X, start.Y), new StylusPoint(end.X, end.Y) };
            return new StrokeCollection { new Stroke(points, attrs) };
        }

        private void ReplaceGeometryPreview(StrokeCollection strokes)
        {
            ClearGeometryPreview();
            _geometryPreviewStrokes = strokes;
            _currentCommitType = CommitReason.CodeInput;
            inkCanvas.Strokes.Add(_geometryPreviewStrokes);
            _currentCommitType = CommitReason.UserInput;
        }

        private void ClearGeometryPreview()
        {
            if (_geometryPreviewStrokes == null || _geometryPreviewStrokes.Count == 0) return;
            _currentCommitType = CommitReason.CodeInput;
            inkCanvas.Strokes.Remove(_geometryPreviewStrokes);
            _currentCommitType = CommitReason.UserInput;
            _geometryPreviewStrokes = null;
        }

        private void CommitGeometryPreview()
        {
            if (_geometryPreviewStrokes == null || _geometryPreviewStrokes.Count == 0) return;
            timeMachine.CommitStrokeUserInputHistory(_geometryPreviewStrokes);
            _geometryPreviewStrokes = null;
        }

        /// <summary>判断事件源是不是某个子件（把柄、关闭按钮），是的话尺身就不该插手。</summary>
        private static bool IsOriginalSourceInside(object source, DependencyObject ancestor)
        {
            var current = source as DependencyObject;
            while (current != null)
            {
                if (ReferenceEquals(current, ancestor)) return true;
                current = VisualTreeHelper.GetParent(current);
            }
            return false;
        }

        private static double GetPointerAngleAround(Point center, Point pointer)
        {
            var v = pointer - center;
            return Math.Atan2(v.Y, v.X) * 180 / Math.PI;
        }

        private static double NormalizeAngle(double angle)
        {
            var normalized = angle % 360.0;
            if (normalized < 0) normalized += 360.0;
            return normalized;
        }

        /// <summary>
        /// 计算尺具绕自身旋转中心旋转后，在覆盖层坐标系中相对自身左上角原点 (Left, Top) 的实际占据范围。
        /// </summary>
        /// <param name="width">尺具未旋转时的宽度</param>
        /// <param name="height">尺具未旋转时的高度</param>
        /// <param name="pivotX">旋转中心在尺具内部的 X 坐标</param>
        /// <param name="pivotY">旋转中心在尺具内部的 Y 坐标</param>
        /// <param name="angleDeg">旋转角度</param>
        private static Rect GetRotatedVisualBounds(double width, double height, double pivotX, double pivotY, double angleDeg)
        {
            var rad = angleDeg * Math.PI / 180.0;
            var cos = Math.Cos(rad);
            var sin = Math.Sin(rad);
            var minX = double.MaxValue;
            var minY = double.MaxValue;
            var maxX = double.MinValue;
            var maxY = double.MinValue;
            foreach (var corner in new[] { new Point(0, 0), new Point(width, 0), new Point(width, height), new Point(0, height) })
            {
                var dx = corner.X - pivotX;
                var dy = corner.Y - pivotY;
                var x = pivotX + (dx * cos) - (dy * sin);
                var y = pivotY + (dx * sin) + (dy * cos);
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
            return new Rect(minX, minY, maxX - minX, maxY - minY);
        }

        /// <summary>
        /// 按尺具旋转后的实际占据范围约束其位置，使尺具整体保留在“屏幕上看得见的那一块”里。
        /// 夹的是当前可见区而不是整块黑板：黑板比窗口大得多，夹在黑板里就等于允许尺具被拖到屏幕外。
        /// </summary>
        /// <param name="origin">期望的尺具左上角位置</param>
        /// <param name="width">尺具未旋转时的宽度</param>
        /// <param name="height">尺具未旋转时的高度</param>
        /// <param name="pivotX">旋转中心在尺具内部的 X 坐标</param>
        /// <param name="pivotY">旋转中心在尺具内部的 Y 坐标</param>
        /// <param name="angleDeg">旋转角度</param>
        private Point ClampToolOrigin(Point origin, double width, double height, double pivotX, double pivotY, double angleDeg)
        {
            var bounds = GetRotatedVisualBounds(width, height, pivotX, pivotY, angleDeg);
            var boxLeft = ClampAxisKeepingVisible(
                origin.X + bounds.X, bounds.Width, BoardVisibleLeft, BoardVisibleWidth, 0);
            // 纵向再留 80px 给左下角的浮动工具栏，和照片的处理保持一致
            var boxTop = ClampAxisKeepingVisible(
                origin.Y + bounds.Y, bounds.Height, BoardVisibleTop, BoardVisibleHeight, 80);

            return new Point(boxLeft - bounds.X, boxTop - bounds.Y);
        }

        /// <summary>
        /// 沿单个坐标轴约束一整块矩形（尺具/照片旋转后的实际占据范围）的位置，让它留在可见区里。
        /// 装得下就整块留在可见区（和传统的“靠左上”夹法完全一致）；装不下（尺子拉得比屏幕还长、
        /// 照片放得比屏幕还大）就退一步，只要求还有 OversizedMinVisibleSpan 那么宽的一段搭在
        /// 可见区里 —— 否则跨度越大越被顶到可见区的左上角，看着就是“东西自己往左上跑”，
        /// 拖也拖不出来。这个余量以前夹的是“矩形中心还在可见区里”，跨度一大两端就永远落在屏幕外，
        /// 尺子够不着把柄；
        /// 缩尺子时更糟：跨度一变小允许的位置整体右移，一帧就把整把尺子顶过去几千像素，
        /// 把柄直接从指头底下飞走（“一拖尺子右端，整块屏幕跟着跳，尺子右侧就看不见了”）。
        /// 改成只要求搭着边，跳动最多也就是这个余量的量级。
        /// </summary>
        /// <param name="boxLeft">矩形左（上）边缘在可见区坐标系里的位置</param>
        /// <param name="boxSize">矩形在这个轴上的跨度</param>
        /// <param name="visibleLeft">可见区左（上）边缘</param>
        /// <param name="visibleSize">可见区在这个轴上的长度</param>
        /// <param name="reserve">这个方向尾部要空出的余量，例如底部留给浮动工具栏的 80px</param>
        private static double ClampAxisKeepingVisible(double boxLeft, double boxSize, double visibleLeft, double visibleSize, double reserve)
        {
            if (boxSize + reserve <= visibleSize)
            {
                return ClampAxis(boxLeft, visibleLeft, visibleLeft + visibleSize - reserve - boxSize);
            }

            //余量本身比矩形还大（窗口特别小时）就退回“左边缘对齐可见区左边缘”，别把矩形推到屏幕外
            var keep = Math.Min(OversizedMinVisibleSpan, boxSize);
            return ClampAxis(boxLeft, visibleLeft - boxSize + keep, visibleLeft + visibleSize - reserve - keep);
        }

        /// <summary>
        /// 约束单个坐标轴上的位置。装不下时由 ClampAxisKeepingCenterVisible 换算好范围，
        /// 这里只在范围本身不成立（浮点误差）时兜底取靠左上的一侧。
        /// </summary>
        private static double ClampAxis(double value, double min, double max)
        {
            return max < min ? min : Clamp(value, min, max);
        }

        /// <summary>
        /// 按当前旋转角度就地约束尺具位置，使旋转后的尺具仍然完整保留在画布内。
        /// </summary>
        private void KeepToolInsideCanvas(Border tool, double width, double height, double pivotX, double pivotY, double angleDeg)
        {
            var left = WpfCanvas.GetLeft(tool);
            var top = WpfCanvas.GetTop(tool);
            if (double.IsNaN(left)) left = 0;
            if (double.IsNaN(top)) top = 0;
            var origin = ClampToolOrigin(new Point(left, top), width, height, pivotX, pivotY, angleDeg);
            WpfCanvas.SetLeft(tool, origin.X);
            WpfCanvas.SetTop(tool, origin.Y);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
