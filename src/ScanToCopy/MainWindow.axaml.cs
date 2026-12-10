using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NAPS2.Images;
using ScanToCopy.Services;

namespace ScanToCopy;

public partial class MainWindow : Window
{
    private readonly ScanService _scanService = new();
    private readonly PrintService _printService = new();
    private bool _isBusy;
    private CancellationTokenSource? _cts;

    // Trạng thái luồng ID Card Copy
    private ProcessedImage? _idCardFrontImage;

    // Trạng thái luồng Book Copy
    private readonly List<ProcessedImage> _bookAcceptedPages = new();
    private ProcessedImage? _bookOriginalRaw;   // ảnh RAW gốc (chưa xoay/crop) của trang đang chỉnh sửa
    private int _bookCurrentRotationDegrees;    // góc xoay đang áp dụng cho trang đang chỉnh sửa
    private int _bookPresetRotationDegrees;     // góc xoay mặc định áp dụng cho mỗi lần quét mới
    private bool _bookEditIsFacingPages;
    private double _cropLeftFrac = 0.05, _cropTopFrac = 0.05, _cropRightFrac = 0.95, _cropBottomFrac = 0.95;
    private double _spineFrac = 0.5;

    // Trạng thái luồng xem trước (preview) trước khi in / lưu PDF
    private ScanResult? _pendingScanResult;
    private PrintJobOptions? _pendingPrintOptions;
    private bool _pendingIsSaveAction;

    // Cấu hình auto-save (persist qua các lần mở app)
    private AppSettings _settings = new();

    public MainWindow()
    {
        InitializeComponent();
        SetupOptions();
        LoadSettings();
    }

    private void SetupOptions()
    {
        foreach (var dpi in AppConfig.AvailableDpiOptions)
            DpiComboBox.Items.Add($"{dpi} DPI");
        DpiComboBox.SelectedIndex = AppConfig.DefaultDpiIndex;

        foreach (var (label, _) in AppConfig.CopyModeOptions)
            CopyModeComboBox.Items.Add(label);
        CopyModeComboBox.SelectedIndex = AppConfig.DefaultCopyModeIndex;

        foreach (var (label, _) in AppConfig.ColorModeOptions)
            ColorModeComboBox.Items.Add(label);
        ColorModeComboBox.SelectedIndex = AppConfig.DefaultColorModeIndex;

        foreach (var n in AppConfig.CopiesOptions)
            CopiesComboBox.Items.Add(n.ToString());
        CopiesComboBox.SelectedIndex = AppConfig.DefaultCopiesIndex;

        // Book Copy: mặc định Off / Auto Crop / không Margin Shift
        BookModeOff.IsChecked = true;
        CropModeAuto.IsChecked = true;
        MarginShiftNone.IsChecked = true;
    }

    private void LoadSettings()
    {
        _settings = SettingsService.Load();
        AutoSaveCheckBox.IsChecked = _settings.AutoSaveEnabled;
        AutoSaveFolderLabel.Text = string.IsNullOrEmpty(_settings.AutoSaveFolderPath)
            ? "Chưa chọn thư mục"
            : _settings.AutoSaveFolderPath;
    }

    private int SelectedDpi => AppConfig.AvailableDpiOptions[Math.Max(0, DpiComboBox.SelectedIndex)];
    private CopyMode SelectedCopyMode => AppConfig.CopyModeOptions[Math.Max(0, CopyModeComboBox.SelectedIndex)].Mode;
    private ColorMode SelectedColorMode => AppConfig.ColorModeOptions[Math.Max(0, ColorModeComboBox.SelectedIndex)].Mode;
    private int SelectedCopies => AppConfig.CopiesOptions[Math.Max(0, CopiesComboBox.SelectedIndex)];

    private BookPageMode SelectedBookMode
    {
        get
        {
            if (BookModeLeftPage.IsChecked == true) return BookPageMode.LeftPage;
            if (BookModeRightPage.IsChecked == true) return BookPageMode.RightPage;
            if (BookModeFacingPages.IsChecked == true) return BookPageMode.FacingPages;
            return BookPageMode.Off;
        }
    }

    private CropMode SelectedCropMode => CropModeManual.IsChecked == true ? CropMode.ManualCrop : CropMode.AutoCrop;

    private SpineOrientation SelectedSpineOrientation =>
        SpineOrientationVertical.IsChecked == true ? SpineOrientation.Vertical : SpineOrientation.Horizontal;

    private MarginShiftDirection SelectedMarginShiftDirection
    {
        get
        {
            if (MarginShiftLeft.IsChecked == true) return MarginShiftDirection.Left;
            if (MarginShiftRight.IsChecked == true) return MarginShiftDirection.Right;
            return MarginShiftDirection.None;
        }
    }

    // ------------------------------------------------------------------
    // Auto-save vào thư mục tùy chọn
    // ------------------------------------------------------------------
    private void OnAutoSaveToggle(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _settings.AutoSaveEnabled = AutoSaveCheckBox.IsChecked == true;
        SettingsService.Save(_settings);
    }

    private async void OnChooseAutoSaveFolderClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Chọn thư mục lưu bản copy",
            AllowMultiple = false,
        });

        if (folders.Count == 0) return;

        var path = folders[0].Path.LocalPath;
        _settings.AutoSaveFolderPath = path;
        AutoSaveFolderLabel.Text = path;
        SettingsService.Save(_settings);
    }

    private void AutoSaveIfEnabled(string pdfPath)
    {
        if (_settings.AutoSaveEnabled && !string.IsNullOrEmpty(_settings.AutoSaveFolderPath))
        {
            try
            {
                var destName = $"copy_{DateTime.Now:yyyyMMdd_HHmmss}.pdf";
                var destPath = Path.Combine(_settings.AutoSaveFolderPath, destName);
                File.Copy(pdfPath, destPath, overwrite: true);
            }
            catch
            {
                // Không làm gián đoạn luồng chính nếu auto-save lỗi
            }
        }
    }

    // ------------------------------------------------------------------
    // COPY: scan -> hiện preview -> chờ xác nhận -> in
    // ------------------------------------------------------------------
    private async void OnCopyClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;

        var dpi = SelectedDpi;
        var copyMode = SelectedCopyMode;
        var colorMode = SelectedColorMode;
        var copies = SelectedCopies;

        var result = await RunScanPhaseAsync(async (progress, token) =>
            await _scanService.ScanAdfToPdfAsync(dpi, colorMode, copyMode, progress, token));

        if (result == null) return;

        _pendingScanResult = result;
        _pendingPrintOptions = new PrintJobOptions
        {
            Sides = copyMode == CopyMode.SimplexToSimplex ? "one-sided" : "two-sided-long-edge",
            NumberUp = 1,
            FitToPage = false,
            Copies = copies,
        };
        _pendingIsSaveAction = false;
        ShowPreviewSingle(result.PreviewImagePath, confirmLabel: "In ngay");
    }

    private async void OnSavePdfClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;

        var dpi = SelectedDpi;
        var copyMode = SelectedCopyMode;
        var colorMode = SelectedColorMode;

        var result = await RunScanPhaseAsync(async (progress, token) =>
            await _scanService.ScanAdfToPdfAsync(dpi, colorMode, copyMode, progress, token));

        if (result == null) return;

        _pendingScanResult = result;
        _pendingPrintOptions = null;
        _pendingIsSaveAction = true;
        ShowPreviewSingle(result.PreviewImagePath, confirmLabel: "Lưu file PDF");
    }

    // ------------------------------------------------------------------
    // Xác nhận preview (dùng chung cho Copy / Save PDF / Book Copy)
    // ------------------------------------------------------------------
    private async void OnConfirmActionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy || _pendingScanResult == null) return;

        var pdfPath = _pendingScanResult.PdfPath;
        var isSave = _pendingIsSaveAction;
        var printOptions = _pendingPrintOptions;

        HidePreview();

        AutoSaveIfEnabled(pdfPath);

        if (isSave)
        {
            await SavePdfToUserLocationAsync(pdfPath);
        }
        else if (printOptions != null)
        {
            await RunPrintPhaseAsync(async (progress, token) =>
                await _printService.PrintAsync(pdfPath, printOptions, progress, token));
        }

        _pendingScanResult = null;
        _pendingPrintOptions = null;
    }

    private void OnCancelPreviewClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        HidePreview();
        _pendingScanResult = null;
        _pendingPrintOptions = null;
        SetStatus("Đã hủy, không in / không lưu.");
    }

    private async Task SavePdfToUserLocationAsync(string pdfPath)
    {
        try
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Lưu file PDF",
                SuggestedFileName = $"scan_{DateTime.Now:yyyyMMdd_HHmmss}.pdf",
                DefaultExtension = "pdf",
                FileTypeChoices = new[] { new FilePickerFileType("PDF") { Patterns = new[] { "*.pdf" } } },
            });

            if (file == null)
            {
                SetStatus("Đã hủy lưu file.");
                return;
            }

            File.Copy(pdfPath, file.Path.LocalPath, overwrite: true);
            SetStatus($"Đã lưu file PDF tại: {file.Path.LocalPath}");
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi khi lưu file: {ex.Message}", isError: true);
        }
    }

    private void ShowPreviewSingle(string imagePath, string confirmLabel)
    {
        try
        {
            using var stream = File.OpenRead(imagePath);
            PreviewImageControl.Source = new Bitmap(stream);
        }
        catch { PreviewImageControl.Source = null; }

        PreviewImageControl.IsVisible = true;
        PreviewThumbnailsScroll.IsVisible = false;
        ConfirmActionButton.Content = confirmLabel;
        PreviewPanel.IsVisible = true;
        SetStatus("Xem trước kết quả scan. Kiểm tra xong thì bấm xác nhận, hoặc hủy nếu scan bị lỗi.");
    }

    private void ShowPreviewMultiple(List<string> imagePaths, string confirmLabel)
    {
        PreviewImageControl.IsVisible = false;
        PreviewThumbnailsPanel.Children.Clear();

        foreach (var path in imagePaths)
        {
            try
            {
                using var stream = File.OpenRead(path);
                var bmp = new Bitmap(stream);
                var img = new Avalonia.Controls.Image
                {
                    Source = bmp,
                    Height = 400,
                    Margin = new Avalonia.Thickness(4),
                };
                PreviewThumbnailsPanel.Children.Add(img);
            }
            catch { /* bỏ qua thumbnail lỗi, không chặn cả preview */ }
        }

        PreviewThumbnailsScroll.IsVisible = true;
        ConfirmActionButton.Content = confirmLabel;
        PreviewPanel.IsVisible = true;
        SetStatus($"Xem trước {imagePaths.Count} trang theo đúng thứ tự sẽ in. " +
                  "Kiểm tra kỹ thứ tự trang và căn lề trước khi bấm In.");
    }

    private void HidePreview()
    {
        PreviewPanel.IsVisible = false;
        PreviewImageControl.Source = null;
        PreviewThumbnailsPanel.Children.Clear();
        PreviewThumbnailsScroll.IsVisible = false;
        PreviewImageControl.IsVisible = true;
    }

    // ------------------------------------------------------------------
    // ID Card Copy
    // ------------------------------------------------------------------
    private async void OnIdCardStartClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;

        var dpi = SelectedDpi;
        var colorMode = SelectedColorMode;

        var front = await RunScanPhaseAsync(async (progress, token) =>
        {
            progress.Report("Đang quét mặt trước CCCD/CMND từ mặt kính ...");
            var img = await _scanService.ScanFlatbedSingleAsync(dpi, colorMode, progress, token);
            progress.Report("Đã quét xong mặt trước. Lật mặt sau CCCD lên mặt kính rồi bấm nút 'Tiếp tục'.");
            return img;
        });

        if (front == null) return;

        _idCardFrontImage = front;
        IdCardBackButton.IsVisible = true;
        IdCardButton.IsEnabled = false;
    }

    private async void OnIdCardBackClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy || _idCardFrontImage == null) return;

        var dpi = SelectedDpi;
        var colorMode = SelectedColorMode;
        var copies = SelectedCopies;
        var frontImage = _idCardFrontImage;

        var pdfPath = await RunScanPhaseAsync(async (progress, token) =>
        {
            progress.Report("Đang quét mặt sau CCCD/CMND từ mặt kính ...");
            var backImage = await _scanService.ScanFlatbedSingleAsync(dpi, colorMode, progress, token);
            var images = new List<ProcessedImage> { frontImage!, backImage };
            return await _scanService.ExportPdfAsync(images, progress);
        });

        _idCardFrontImage = null;
        IdCardBackButton.IsVisible = false;
        IdCardButton.IsEnabled = true;

        if (pdfPath == null) return;

        var printOptions = new PrintJobOptions
        {
            Sides = "one-sided",
            NumberUp = 2,
            NumberUpLayout = AppConfig.IdCardNumberUpLayout,
            FitToPage = AppConfig.IdCardFitToPage,
            Copies = copies,
        };

        AutoSaveIfEnabled(pdfPath);
        await RunPrintPhaseAsync(async (progress, token) =>
            await _printService.PrintAsync(pdfPath, printOptions, progress, token));
    }

    // ------------------------------------------------------------------
    // BOOK COPY
    // ------------------------------------------------------------------

    private void OnRotatePresetClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out var deg))
        {
            _bookPresetRotationDegrees = deg;
            foreach (var b in new[] { RotateBtn0, RotateBtn90, RotateBtn180, RotateBtn270 })
                b.Background = Avalonia.Media.Brushes.Transparent;
            btn.Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#3B82F6"));
        }
    }

    private async void OnBookScanPageClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;

        if (SelectedBookMode == BookPageMode.Off)
        {
            SetStatus("Chọn chế độ Left Page / Right Page / Facing Pages trước khi quét.", isError: true);
            return;
        }

        await ScanNewBookPageAsync(autoDeskew: false);
    }

    private async void OnAutoStraightenClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy || _bookOriginalRaw == null) return;
        await ScanNewBookPageAsync(autoDeskew: true);
    }

    private async void OnBookReplaceClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;
        await ScanNewBookPageAsync(autoDeskew: false);
    }

    /// <summary>Quét 1 trang mới cho Book Copy (dùng chung cho Quét trang / Replace / Auto Straighten).</summary>
    private async Task ScanNewBookPageAsync(bool autoDeskew)
    {
        var mode = SelectedBookMode;
        if (mode == BookPageMode.Off) return;

        var dpi = SelectedDpi;
        var colorMode = SelectedColorMode;

        var raw = await RunScanPhaseAsync(async (progress, token) =>
            await _scanService.ScanBookPageRawAsync(dpi, colorMode, autoDeskew, progress, token));

        if (raw == null) return;

        _bookOriginalRaw = raw;
        _bookCurrentRotationDegrees = _bookPresetRotationDegrees;
        _bookEditIsFacingPages = mode == BookPageMode.FacingPages;
        _spineFrac = AppConfig.DefaultSpinePositionPercent / 100.0;

        RecomputeCropFromAutoDetect();

        AutoStraightenButton.IsEnabled = true;
        BookEditPanel.IsVisible = true;
        BookEditHintText.Text = _bookEditIsFacingPages
            ? "Kéo khung xanh để chỉnh crop (nếu chọn Manual Crop). Kéo tay cầm đỏ để xác định đúng gáy sách."
            : "Kéo khung xanh để chỉnh crop (nếu chọn Manual Crop).";

        RefreshBookEditPreview();
        SetStatus($"Đã quét xong. Kiểm tra/chỉnh sửa rồi bấm Accept để thêm vào tài liệu " +
                  $"({_bookAcceptedPages.Count} trang đã chấp nhận).");
    }

    /// <summary>Dò lại vùng nội dung (Auto Crop) làm điểm khởi đầu hợp lý cho khung crop.</summary>
    private void RecomputeCropFromAutoDetect()
    {
        if (_bookOriginalRaw == null) return;

        var (w, h) = _scanService.MeasureActualSize(_bookOriginalRaw);
        var bounds = _scanService.DetectContentBounds(_bookOriginalRaw);

        _cropLeftFrac = Math.Clamp((double)bounds.Left / w, 0, 0.9);
        _cropTopFrac = Math.Clamp((double)bounds.Top / h, 0, 0.9);
        _cropRightFrac = Math.Clamp((double)bounds.Right / w, _cropLeftFrac + 0.05, 1);
        _cropBottomFrac = Math.Clamp((double)bounds.Bottom / h, _cropTopFrac + 0.05, 1);
    }

    /// <summary>Lấy ảnh đang làm việc hiện tại (ảnh gốc đã xoay theo góc hiện tại).</summary>
    private (ProcessedImage Image, int Width, int Height) GetCurrentBookWorkingImage()
    {
        if (_bookOriginalRaw == null) throw new InvalidOperationException("Chưa có trang nào đang chỉnh sửa.");
        return _scanService.Rotate(_bookOriginalRaw, _bookCurrentRotationDegrees);
    }

    private void OnBookEditRotateClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_bookOriginalRaw == null) return;
        _bookCurrentRotationDegrees = (_bookCurrentRotationDegrees + 90) % 360;
        RecomputeCropFromAutoDetect(); // kích thước đổi khi xoay 90/270 nên dò lại crop
        RefreshBookEditPreview();
    }

    private void OnBookDeleteClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _bookOriginalRaw = null;
        BookEditPanel.IsVisible = false;
        SetStatus($"Đã xóa trang vừa quét. ({_bookAcceptedPages.Count} trang đã chấp nhận).");
    }

    private void OnBookAcceptClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_bookOriginalRaw == null) return;

        var dpi = SelectedDpi;
        var mode = SelectedBookMode;
        var (workingImg, w, h) = GetCurrentBookWorkingImage();

        var cropBounds = (
            Left: (int)Math.Round(_cropLeftFrac * w),
            Top: (int)Math.Round(_cropTopFrac * h),
            Right: (int)Math.Round(_cropRightFrac * w),
            Bottom: (int)Math.Round(_cropBottomFrac * h));

        double borderTop = (double)(BorderEraseTopInput.Value ?? 0);
        double borderBottom = (double)(BorderEraseBottomInput.Value ?? 0);
        double borderLeft = (double)(BorderEraseLeftInput.Value ?? 0);
        double borderRight = (double)(BorderEraseRightInput.Value ?? 0);
        var marginDir = SelectedMarginShiftDirection;
        double marginShiftMm = MarginShiftSlider.Value;
        double centerEraseMm = CenterEraseSlider.Value;

        if (mode == BookPageMode.FacingPages)
        {
            var (left, right) = _scanService.FinalizeFacingPages(
                workingImg, dpi, cropBounds, _spineFrac, centerEraseMm,
                borderTop, borderBottom, borderLeft, borderRight, marginDir, marginShiftMm,
                SelectedSpineOrientation);
            _bookAcceptedPages.Add(left);
            _bookAcceptedPages.Add(right);
        }
        else
        {
            var page = _scanService.FinalizeSinglePage(
                workingImg, dpi, cropBounds,
                borderTop, borderBottom, borderLeft, borderRight, marginDir, marginShiftMm);
            _bookAcceptedPages.Add(page);
        }

        _bookOriginalRaw = null;
        BookEditPanel.IsVisible = false;
        BookFinishButton.IsEnabled = _bookAcceptedPages.Count > 0;
        BookResetButton.IsEnabled = _bookAcceptedPages.Count > 0;
        SetStatus($"Đã thêm vào tài liệu. Hiện có {_bookAcceptedPages.Count} trang. Quét tiếp hoặc bấm Hoàn tất.");
    }

    private void OnBookResetClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy) return;

        _bookAcceptedPages.Clear();
        _bookOriginalRaw = null;
        BookEditPanel.IsVisible = false;
        BookFinishButton.IsEnabled = false;
        BookResetButton.IsEnabled = false;
        BookStatusText.Text = "Chưa quét trang nào.";
        SetStatus("Đã xóa toàn bộ, bắt đầu lại.");
    }

    private record BookFinishResult(string PdfPath, List<string> PreviewPaths);

    private async void OnBookFinishClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isBusy || _bookAcceptedPages.Count == 0) return;

        var duplex = BookDuplexCheckBox.IsChecked == true;
        var combine2Up = BookCombine2UpCheckBox.IsChecked == true;
        var copies = SelectedCopies;
        var pagesCopy = new List<ProcessedImage>(_bookAcceptedPages);

        var result = await RunScanPhaseAsync(async (progress, token) =>
        {
            progress.Report("Đang xuất PDF ...");
            var pdfPath = await _scanService.ExportPdfAsync(pagesCopy, progress);
            token.ThrowIfCancellationRequested();

            progress.Report("Đang tạo ảnh xem trước từng trang ...");
            var previewPaths = pagesCopy.Select(p => _scanService.SavePreviewImage(p)).ToList();

            return new BookFinishResult(pdfPath, previewPaths);
        });

        _bookAcceptedPages.Clear();
        BookFinishButton.IsEnabled = false;
        BookResetButton.IsEnabled = false;
        BookStatusText.Text = "Chưa quét trang nào.";

        if (result == null) return;

        _pendingScanResult = new ScanResult(result.PdfPath, result.PreviewPaths.FirstOrDefault() ?? "");
        _pendingPrintOptions = new PrintJobOptions
        {
            Sides = duplex ? "two-sided-long-edge" : "one-sided",
            NumberUp = combine2Up ? 2 : 1,
            NumberUpLayout = "lrtb",
            FitToPage = combine2Up,
            ForceExactScale = !combine2Up,
            Copies = copies,
        };
        _pendingIsSaveAction = false;

        ShowPreviewMultiple(result.PreviewPaths, confirmLabel: "In ngay");
    }

    // ---- Hiển thị + tương tác kéo-thả khung crop / đường gáy sách ----

    private void RefreshBookEditPreview()
    {
        var (img, w, h) = GetCurrentBookWorkingImage();

        const double maxDisplayHeight = 480;
        double aspect = h > 0 ? (double)w / h : 1;
        double dispH = maxDisplayHeight;
        double dispW = dispH * aspect;

        BookEditOverlayCanvas.Width = dispW;
        BookEditOverlayCanvas.Height = dispH;

        BookEditImageControl.Width = dispW;
        BookEditImageControl.Height = dispH;
        Canvas.SetLeft(BookEditImageControl, 0);
        Canvas.SetTop(BookEditImageControl, 0);

        var previewPath = _scanService.SavePreviewImage(img);
        try
        {
            using var stream = File.OpenRead(previewPath);
            BookEditImageControl.Source = new Bitmap(stream);
        }
        catch { BookEditImageControl.Source = null; }
        finally
        {
            try { File.Delete(previewPath); } catch { /* best effort */ }
        }

        bool manualCrop = SelectedCropMode == CropMode.ManualCrop;
        ManualCropSlidersPanel.IsVisible = manualCrop;
        SpineOrientationPanel.IsVisible = _bookEditIsFacingPages;
        SpineSliderPanel.IsVisible = _bookEditIsFacingPages;

        // Đồng bộ giá trị slider theo vùng crop vừa auto-detect (không kích
        // hoạt vòng lặp vô hạn vì UpdateCropVisual/UpdateSpineVisual không
        // tự đổi lại giá trị slider).
        CropLeftSlider.Value = _cropLeftFrac * 100;
        CropTopSlider.Value = _cropTopFrac * 100;
        CropRightSlider.Value = _cropRightFrac * 100;
        CropBottomSlider.Value = _cropBottomFrac * 100;
        SpinePositionSlider.Value = _spineFrac * 100;

        UpdateCropVisual();
        UpdateSpineVisual();
    }

    private void UpdateCropVisual()
    {
        double w = BookEditOverlayCanvas.Width, h = BookEditOverlayCanvas.Height;
        if (w <= 0 || h <= 0) return;

        double x = _cropLeftFrac * w, y = _cropTopFrac * h;
        double cw = Math.Max(0, (_cropRightFrac - _cropLeftFrac) * w);
        double ch = Math.Max(0, (_cropBottomFrac - _cropTopFrac) * h);

        Canvas.SetLeft(CropRectVisual, x);
        Canvas.SetTop(CropRectVisual, y);
        CropRectVisual.Width = cw;
        CropRectVisual.Height = ch;
    }

    private void UpdateSpineVisual()
    {
        double w = BookEditOverlayCanvas.Width, h = BookEditOverlayCanvas.Height;
        SpineLineVisual.IsVisible = _bookEditIsFacingPages;
        if (!_bookEditIsFacingPages || w <= 0 || h <= 0) return;

        var orientation = SelectedSpineOrientation;

        if (orientation == SpineOrientation.Vertical)
        {
            // Gáy thẳng đứng: đường kẻ DỌC
            double sx = _spineFrac * w;
            SpineLineVisual.Width = 4;
            SpineLineVisual.Height = h;
            Canvas.SetLeft(SpineLineVisual, sx - 2);
            Canvas.SetTop(SpineLineVisual, 0);
        }
        else
        {
            // Gáy nằm ngang: đường kẻ NGANG
            double sy = _spineFrac * h;
            SpineLineVisual.Width = w;
            SpineLineVisual.Height = 4;
            Canvas.SetLeft(SpineLineVisual, 0);
            Canvas.SetTop(SpineLineVisual, sy - 2);
        }
    }

    /// <summary>Chỉnh crop bằng thanh trượt (thay cho kéo-thả trực tiếp trên ảnh,
    /// vì kéo-thả bị ScrollViewer bên ngoài "cướp" sự kiện chuột).</summary>
    private void OnCropSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // Đảm bảo Left luôn nhỏ hơn Right ít nhất 5%, Top nhỏ hơn Bottom ít nhất 5%
        if (CropLeftSlider.Value > CropRightSlider.Value - 5)
            CropLeftSlider.Value = Math.Max(0, CropRightSlider.Value - 5);
        if (CropTopSlider.Value > CropBottomSlider.Value - 5)
            CropTopSlider.Value = Math.Max(0, CropBottomSlider.Value - 5);

        _cropLeftFrac = CropLeftSlider.Value / 100.0;
        _cropTopFrac = CropTopSlider.Value / 100.0;
        _cropRightFrac = CropRightSlider.Value / 100.0;
        _cropBottomFrac = CropBottomSlider.Value / 100.0;

        CropLeftValueLabel.Text = $"{CropLeftSlider.Value:0}%";
        CropTopValueLabel.Text = $"{CropTopSlider.Value:0}%";
        CropRightValueLabel.Text = $"{CropRightSlider.Value:0}%";
        CropBottomValueLabel.Text = $"{CropBottomSlider.Value:0}%";

        UpdateCropVisual();
    }

    private void OnSpineSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        _spineFrac = SpinePositionSlider.Value / 100.0;
        SpinePositionValueLabel.Text = $"{SpinePositionSlider.Value:0}%";
        UpdateSpineVisual();
    }

    private void OnCenterEraseChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        CenterEraseValueLabel.Text = $"{CenterEraseSlider.Value:0} mm";
    }

    private void OnMarginShiftChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        MarginShiftValueLabel.Text = $"{MarginShiftSlider.Value:0} mm";
    }

    // ------------------------------------------------------------------
    // Helper chạy tác vụ nền có thể hủy (scan phase)
    // ------------------------------------------------------------------
    private async Task<T?> RunScanPhaseAsync<T>(Func<IProgress<string>, CancellationToken, Task<T>> action) where T : class
    {
        _isBusy = true;
        SetControlsEnabled(false);
        CancelBusyButton.IsVisible = true;
        ProgressIndicator.IsVisible = true;
        _cts = new CancellationTokenSource();

        var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => SetStatus(msg)));

        try
        {
            return await action(progress, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã hủy.");
            return null;
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi: {ex.Message}", isError: true);
            return null;
        }
        finally
        {
            _isBusy = false;
            SetControlsEnabled(true);
            CancelBusyButton.IsVisible = false;
            ProgressIndicator.IsVisible = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task RunPrintPhaseAsync(Func<IProgress<string>, CancellationToken, Task> action)
    {
        _isBusy = true;
        SetControlsEnabled(false);
        CancelBusyButton.IsVisible = true;
        ProgressIndicator.IsVisible = true;
        _cts = new CancellationTokenSource();

        var progress = new Progress<string>(msg => Dispatcher.UIThread.Post(() => SetStatus(msg)));

        try
        {
            await action(progress, _cts.Token);
            SetStatus("Hoàn tất! Vui lòng lấy bản in tại máy in.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Đã hủy lệnh in.");
        }
        catch (Exception ex)
        {
            SetStatus($"Lỗi: {ex.Message}", isError: true);
        }
        finally
        {
            _isBusy = false;
            SetControlsEnabled(true);
            CancelBusyButton.IsVisible = false;
            ProgressIndicator.IsVisible = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void OnCancelBusyClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _cts?.Cancel();
    }

    private void SetControlsEnabled(bool enabled)
    {
        CopyButton.IsEnabled = enabled;
        SavePdfButton.IsEnabled = enabled;
        IdCardButton.IsEnabled = enabled && !IdCardBackButton.IsVisible;
        IdCardBackButton.IsEnabled = enabled;
        ConfirmActionButton.IsEnabled = enabled;
        CancelPreviewButton.IsEnabled = enabled;

        BookScanPageButton.IsEnabled = enabled;
        AutoStraightenButton.IsEnabled = enabled && _bookOriginalRaw != null;
        BookRotate90Button.IsEnabled = enabled;
        BookDeleteButton.IsEnabled = enabled;
        BookReplaceButton.IsEnabled = enabled;
        BookAcceptButton.IsEnabled = enabled;
        BookFinishButton.IsEnabled = enabled && _bookAcceptedPages.Count > 0;
        BookResetButton.IsEnabled = enabled && _bookAcceptedPages.Count > 0;
    }

    private void SetStatus(string message, bool isError = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = isError ? Avalonia.Media.Brushes.Red : Avalonia.Media.Brushes.Gray;
    }
}
