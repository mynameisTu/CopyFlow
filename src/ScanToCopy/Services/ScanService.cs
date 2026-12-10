using NAPS2.Images;
using NAPS2.Images.ImageSharp;
using NAPS2.Images.Transforms;
using NAPS2.Pdf;
using NAPS2.Scan;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace ScanToCopy.Services;

public record ScanResult(string PdfPath, string PreviewImagePath);

/// <summary>
/// Bọc toàn bộ logic gọi NAPS2.Sdk để scan tài liệu từ Fujitsu fi-6230dj
/// (qua driver SANE) và xuất ra file PDF + ảnh xem trước.
///
/// Book Copy: mọi phép chỉnh sửa (crop, border erase, margin shift, tách
/// trang gáy sách) đều được TÍNH GỘP THÀNH 1 CropTransform DUY NHẤT tại
/// bước "Accept" cuối cùng - không chồng nhiều crop liên tiếp - để tránh
/// sai lệch toạ độ. Kích thước ảnh luôn được ĐO THẬT (Render) chứ không
/// đoán theo mm lý thuyết.
/// </summary>
public class ScanService : IDisposable
{
    private readonly ScanningContext _scanningContext;
    private readonly ScanController _controller;

    public ScanService()
    {
        _scanningContext = new ScanningContext(new ImageSharpImageContext());
        _controller = new ScanController(_scanningContext);
    }

    public async Task<List<ScanDevice>> ListDevicesAsync()
    {
        var devices = await _controller.GetDeviceList(Driver.Sane);
        return devices.ToList();
    }

    public async Task<ScanDevice> FindScannerAsync()
    {
        var devices = await ListDevicesAsync();
        var device = devices.FirstOrDefault(d =>
            d.Name.Contains(AppConfig.ScannerNameContains, StringComparison.OrdinalIgnoreCase));

        if (device == null)
        {
            throw new InvalidOperationException(
                $"Không tìm thấy máy scan chứa tên '{AppConfig.ScannerNameContains}'. " +
                $"Các thiết bị tìm thấy: {string.Join(", ", devices.Select(d => d.Name))}. " +
                "Kiểm tra cáp USB, driver SANE (xem README), và chỉnh lại AppConfig.ScannerNameContains cho khớp.");
        }

        return device;
    }

    private static BitDepth ToBitDepth(ColorMode colorMode) => colorMode switch
    {
        ColorMode.Color => BitDepth.Color,
        ColorMode.Grayscale => BitDepth.Grayscale,
        ColorMode.BlackAndWhite => BitDepth.BlackAndWhite,
        _ => BitDepth.Color,
    };

    private static int MmToPx(double mm, int dpi) => (int)Math.Round(mm / 25.4 * dpi);

    /// <summary>Đo kích thước THẬT của ảnh (pixel) bằng cách render ra IMemoryImage.</summary>
    public (int Width, int Height) MeasureActualSize(ProcessedImage image)
    {
        using var rendered = _scanningContext.ImageContext.Render(image);
        return (rendered.Width, rendered.Height);
    }

    // ------------------------------------------------------------------
    // Copy thường qua ADF
    // ------------------------------------------------------------------
    public async Task<ScanResult> ScanAdfToPdfAsync(
        int dpi, ColorMode colorMode, CopyMode copyMode,
        IProgress<string>? progress = null, CancellationToken cancelToken = default)
    {
        progress?.Report("Đang tìm máy scan fi-6230dj ...");
        var device = await FindScannerAsync();

        var adfOptions = new ScanOptions
        {
            Device = device,
            Driver = Driver.Sane,
            Dpi = dpi,
            PaperSource = copyMode == CopyMode.DuplexToDuplex ? PaperSource.Duplex : PaperSource.Feeder,
            PageSize = AppConfig.PageSizeName == "A4" ? PageSize.A4 : PageSize.Letter,
            BitDepth = ToBitDepth(colorMode),
            Brightness = AppConfig.Brightness,
            Contrast = AppConfig.Contrast,
            ExcludeBlankPages = AppConfig.ExcludeBlankPages,
            BlankPageWhiteThreshold = AppConfig.BlankPageWhiteThreshold,
            BlankPageCoverageThreshold = AppConfig.BlankPageCoverageThreshold,
        };

        var images = new List<ProcessedImage>();
        bool usedFlatbedFallback = false;

        try
        {
            progress?.Report($"Đang kiểm tra khay ADF và scan ở {dpi} DPI ...");
            await foreach (var image in _controller.Scan(adfOptions, cancelToken))
            {
                images.Add(image);
                progress?.Report($"Đã scan {images.Count} trang từ ADF ...");
            }
            cancelToken.ThrowIfCancellationRequested();

            if (images.Count == 0)
            {
                throw new InvalidOperationException("Khay ADF không có giấy.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Không có giấy trong ADF (hoặc lỗi khác) -> tự động chuyển
            // sang quét từ mặt kính (flatbed) làm phương án dự phòng.
            progress?.Report($"Không quét được từ khay ADF ({ex.Message}). Đang chuyển sang mặt kính (flatbed) ...");
            usedFlatbedFallback = true;
            images.Clear();

            var flatbedOptions = new ScanOptions
            {
                Device = device,
                Driver = Driver.Sane,
                Dpi = dpi,
                PaperSource = PaperSource.Flatbed,
                PageSize = AppConfig.PageSizeName == "A4" ? PageSize.A4 : PageSize.Letter,
                BitDepth = ToBitDepth(colorMode),
                Brightness = AppConfig.Brightness,
                Contrast = AppConfig.Contrast,
            };

            await foreach (var image in _controller.Scan(flatbedOptions, cancelToken))
            {
                images.Add(image);
                break; // flatbed chỉ có 1 trang
            }
            cancelToken.ThrowIfCancellationRequested();

            if (images.Count == 0)
            {
                throw new InvalidOperationException(
                    "Không tìm thấy giấy ở cả khay ADF lẫn mặt kính. Kiểm tra lại vị trí đặt giấy.");
            }
        }

        if (usedFlatbedFallback)
        {
            progress?.Report("Đã scan từ mặt kính (flatbed) do không có giấy trong ADF.");
        }

        var pdfPath = await ExportPdfAsync(images, progress);
        var previewPath = SavePreviewImage(images[0]);
        return new ScanResult(pdfPath, previewPath);
    }

    // ------------------------------------------------------------------
    // Flatbed RAW dùng chung (ID Card + Book Copy)
    // ------------------------------------------------------------------
    private async Task<ProcessedImage> ScanFlatbedRawAsync(
        int dpi, BitDepth bitDepth, string pageSizeName, bool autoDeskew,
        IProgress<string>? progress, CancellationToken cancelToken)
    {
        progress?.Report("Đang tìm máy scan fi-6230dj ...");
        var device = await FindScannerAsync();

        var options = new ScanOptions
        {
            Device = device,
            Driver = Driver.Sane,
            Dpi = dpi,
            PaperSource = PaperSource.Flatbed,
            PageSize = pageSizeName == "A4" ? PageSize.A4 : PageSize.Letter,
            BitDepth = bitDepth,
            Brightness = AppConfig.Brightness,
            Contrast = AppConfig.Contrast,
            AutoDeskew = autoDeskew,
        };

        progress?.Report(autoDeskew
            ? $"Đang scan lại ở {dpi} DPI với Auto Straighten ..."
            : $"Đang scan ở {dpi} DPI (mặt kính) ...");
        ProcessedImage? result = null;
        await foreach (var image in _controller.Scan(options, cancelToken))
        {
            result = image;
            break;
        }

        cancelToken.ThrowIfCancellationRequested();

        if (result == null)
        {
            throw new InvalidOperationException("Không quét được ảnh từ mặt kính. Kiểm tra vị trí đặt lên kính.");
        }

        return result;
    }

    // ------------------------------------------------------------------
    // ID Card Copy - auto-crop theo nội dung thật
    // ------------------------------------------------------------------
    public async Task<ProcessedImage> ScanFlatbedSingleAsync(
        int dpi, ColorMode colorMode,
        IProgress<string>? progress = null, CancellationToken cancelToken = default)
    {
        var raw = await ScanFlatbedRawAsync(dpi, ToBitDepth(colorMode), AppConfig.IdCardPageSizeName, false, progress, cancelToken);

        progress?.Report("Đang phân tích ảnh để tự động cắt theo nội dung thẻ ...");
        var bounds = DetectContentBounds(raw);

        int marginPx = MmToPx(AppConfig.ContentDetectMarginMm, dpi);
        var (imgW, imgH) = MeasureActualSize(raw);
        int left = Math.Max(0, bounds.Left - marginPx);
        int top = Math.Max(0, bounds.Top - marginPx);
        int right = Math.Min(imgW - 1, bounds.Right + marginPx);
        int bottom = Math.Min(imgH - 1, bounds.Bottom + marginPx);

        var cropTransform = new CropTransform(
            left: left, right: imgW - 1 - right, top: top, bottom: imgH - 1 - bottom,
            originalWidth: imgW, originalHeight: imgH);

        return raw.WithTransform(cropTransform, disposeSelf: true);
    }

    // ------------------------------------------------------------------
    // BOOK COPY
    // ------------------------------------------------------------------

    /// <summary>
    /// Quét 1 lần từ mặt kính cho Book Copy (áp dụng cho cả Left Page,
    /// Right Page, và Facing Pages - khác biệt chỉ nằm ở bước xử lý sau).
    /// </summary>
    public async Task<ProcessedImage> ScanBookPageRawAsync(
        int dpi, ColorMode colorMode, bool autoDeskew,
        IProgress<string>? progress = null, CancellationToken cancelToken = default)
    {
        return await ScanFlatbedRawAsync(dpi, ToBitDepth(colorMode), AppConfig.BookPageSizeName, autoDeskew, progress, cancelToken);
    }

    /// <summary>
    /// Xoay ảnh theo góc chỉ định (0/90/180/270 độ theo chiều kim đồng hồ).
    /// Trả về ảnh mới đã xoay + kích thước thật đo lại sau khi xoay.
    /// </summary>
    public (ProcessedImage Image, int Width, int Height) Rotate(ProcessedImage image, int degrees)
    {
        var normalized = ((degrees % 360) + 360) % 360;
        if (normalized == 0)
        {
            var (w0, h0) = MeasureActualSize(image);
            return (image, w0, h0);
        }

        var rotated = image.WithTransform(new RotationTransform(normalized), disposeSelf: false);
        var (w, h) = MeasureActualSize(rotated);
        return (rotated, w, h);
    }

    /// <summary>
    /// Auto Crop: dò mép giấy/nội dung bằng edge detection theo độ sáng
    /// (KHÔNG dùng AI) - trả về toạ độ pixel (left, top, right, bottom).
    /// </summary>
    public (int Left, int Top, int Right, int Bottom) DetectContentBounds(ProcessedImage image)
    {
        var tempPath = SavePreviewImage(image);
        try
        {
            using var img = Image.Load<L8>(tempPath);
            int w = img.Width;
            int h = img.Height;

            int step = Math.Max(1, Math.Min(w, h) / 1000);
            byte threshold = AppConfig.ContentDetectBrightnessThreshold;
            double minRatio = AppConfig.ContentDetectMinBrightRatio;

            bool RowHasContent(int y)
            {
                int bright = 0, total = 0;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    if (img[x, y].PackedValue > threshold) bright++;
                }
                return total > 0 && (bright / (double)total) > minRatio;
            }

            bool ColHasContent(int x)
            {
                int bright = 0, total = 0;
                for (int y = 0; y < h; y += step)
                {
                    total++;
                    if (img[x, y].PackedValue > threshold) bright++;
                }
                return total > 0 && (bright / (double)total) > minRatio;
            }

            int top = 0;
            while (top < h - step && !RowHasContent(top)) top += step;

            int bottom = h - 1;
            while (bottom > top + step && !RowHasContent(bottom)) bottom -= step;

            int left = 0;
            while (left < w - step && !ColHasContent(left)) left += step;

            int right = w - 1;
            while (right > left + step && !ColHasContent(right)) right -= step;

            return (left, top, right, bottom);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// Áp dụng TẤT CẢ chỉnh sửa cuối cùng cho chế độ Left Page / Right Page
    /// (1 trang duy nhất) THÀNH 1 PHÉP CROP DUY NHẤT: vùng crop (auto hoặc
    /// manual) + Border Erase + Margin Shift.
    /// </summary>
    public ProcessedImage FinalizeSinglePage(
        ProcessedImage image, int dpi,
        (int Left, int Top, int Right, int Bottom) cropBoundsPx,
        double borderTopMm, double borderBottomMm, double borderLeftMm, double borderRightMm,
        MarginShiftDirection marginDir, double marginShiftMm)
    {
        var (imgW, imgH) = MeasureActualSize(image);

        int cLeft = cropBoundsPx.Left + MmToPx(borderLeftMm, dpi);
        int cTop = cropBoundsPx.Top + MmToPx(borderTopMm, dpi);
        int cRight = cropBoundsPx.Right - MmToPx(borderRightMm, dpi);
        int cBottom = cropBoundsPx.Bottom - MmToPx(borderBottomMm, dpi);

        int shiftPx = MmToPx(marginShiftMm, dpi);
        if (marginDir == MarginShiftDirection.Left) cRight -= shiftPx;
        else if (marginDir == MarginShiftDirection.Right) cLeft += shiftPx;

        cLeft = Math.Clamp(cLeft, 0, imgW - 2);
        cTop = Math.Clamp(cTop, 0, imgH - 2);
        cRight = Math.Clamp(cRight, cLeft + 1, imgW - 1);
        cBottom = Math.Clamp(cBottom, cTop + 1, imgH - 1);

        var transform = new CropTransform(
            left: cLeft, right: imgW - 1 - cRight, top: cTop, bottom: imgH - 1 - cBottom,
            originalWidth: imgW, originalHeight: imgH);

        return image.WithTransform(transform, disposeSelf: false);
    }

    /// <summary>
    /// Tương tự FinalizeSinglePage nhưng cho Facing Pages: tách đôi theo vị
    /// trí gáy sách (spineFraction: 0-1, tính theo % chiều dài VÙNG CROP
    /// dọc theo hướng gáy, do user kéo xác định) + Center Erase, mỗi nửa
    /// cũng áp Border Erase/Margin Shift trong cùng 1 lần crop.
    ///
    /// orientation = Horizontal: gáy nằm ngang, tách trang TRÊN/DƯỚI
    /// (trả về Left = trang trên, Right = trang dưới).
    /// orientation = Vertical: gáy thẳng đứng, tách trang TRÁI/PHẢI như cũ.
    /// </summary>
    public (ProcessedImage Left, ProcessedImage Right) FinalizeFacingPages(
        ProcessedImage image, int dpi,
        (int Left, int Top, int Right, int Bottom) cropBoundsPx,
        double spineFraction, double centerEraseMm,
        double borderTopMm, double borderBottomMm, double borderLeftMm, double borderRightMm,
        MarginShiftDirection marginDir, double marginShiftMm,
        SpineOrientation orientation)
    {
        var (imgW, imgH) = MeasureActualSize(image);

        int topBorderPx = MmToPx(borderTopMm, dpi);
        int bottomBorderPx = MmToPx(borderBottomMm, dpi);
        int leftBorderPx = MmToPx(borderLeftMm, dpi);
        int rightBorderPx = MmToPx(borderRightMm, dpi);
        int eraseHalfPx = MmToPx(centerEraseMm, dpi) / 2;
        int shiftPx = MmToPx(marginShiftMm, dpi);

        if (orientation == SpineOrientation.Vertical)
        {
            // Gáy thẳng đứng -> tách trái/phải (theo trục X)
            int cTop = Math.Clamp(cropBoundsPx.Top + topBorderPx, 0, imgH - 2);
            int cBottom = Math.Clamp(cropBoundsPx.Bottom - bottomBorderPx, cTop + 1, imgH - 1);

            int contentLeft = cropBoundsPx.Left;
            int contentRight = cropBoundsPx.Right;
            int contentWidth = Math.Max(1, contentRight - contentLeft);
            int spineX = contentLeft + (int)Math.Round(contentWidth * Math.Clamp(spineFraction, 0, 1));

            int leftStart = contentLeft + leftBorderPx;
            int leftEnd = spineX - eraseHalfPx;
            int rightStart = spineX + eraseHalfPx;
            int rightEnd = contentRight - rightBorderPx;

            if (marginDir == MarginShiftDirection.Left) { leftEnd -= shiftPx; rightEnd -= shiftPx; }
            else if (marginDir == MarginShiftDirection.Right) { leftStart += shiftPx; rightStart += shiftPx; }

            leftStart = Math.Clamp(leftStart, 0, imgW - 2);
            leftEnd = Math.Clamp(leftEnd, leftStart + 1, imgW - 1);
            rightStart = Math.Clamp(rightStart, 0, imgW - 2);
            rightEnd = Math.Clamp(rightEnd, rightStart + 1, imgW - 1);

            var leftTransform = new CropTransform(
                left: leftStart, right: imgW - 1 - leftEnd, top: cTop, bottom: imgH - 1 - cBottom,
                originalWidth: imgW, originalHeight: imgH);
            var leftHalf = image.WithTransform(leftTransform, disposeSelf: false);

            var rightTransform = new CropTransform(
                left: rightStart, right: imgW - 1 - rightEnd, top: cTop, bottom: imgH - 1 - cBottom,
                originalWidth: imgW, originalHeight: imgH);
            var rightHalf = image.WithTransform(rightTransform, disposeSelf: true);

            return (leftHalf, rightHalf);
        }
        else
        {
            // Gáy nằm ngang -> tách trên/dưới (theo trục Y)
            int cLeft = Math.Clamp(cropBoundsPx.Left + leftBorderPx, 0, imgW - 2);
            int cRight = Math.Clamp(cropBoundsPx.Right - rightBorderPx, cLeft + 1, imgW - 1);

            int contentTop = cropBoundsPx.Top;
            int contentBottom = cropBoundsPx.Bottom;
            int contentHeight = Math.Max(1, contentBottom - contentTop);
            int spineY = contentTop + (int)Math.Round(contentHeight * Math.Clamp(spineFraction, 0, 1));

            int topStart = contentTop + topBorderPx;
            int topEnd = spineY - eraseHalfPx;
            int bottomStart = spineY + eraseHalfPx;
            int bottomEnd = contentBottom - bottomBorderPx;

            if (marginDir == MarginShiftDirection.Left) { topEnd -= shiftPx; bottomEnd -= shiftPx; }
            else if (marginDir == MarginShiftDirection.Right) { topStart += shiftPx; bottomStart += shiftPx; }

            topStart = Math.Clamp(topStart, 0, imgH - 2);
            topEnd = Math.Clamp(topEnd, topStart + 1, imgH - 1);
            bottomStart = Math.Clamp(bottomStart, 0, imgH - 2);
            bottomEnd = Math.Clamp(bottomEnd, bottomStart + 1, imgH - 1);

            // "Left" = trang TRÊN, "Right" = trang DƯỚI (để tương thích với
            // thứ tự thêm vào tài liệu như cũ: trang 1 rồi trang 2).
            var topTransform = new CropTransform(
                left: cLeft, right: imgW - 1 - cRight, top: topStart, bottom: imgH - 1 - topEnd,
                originalWidth: imgW, originalHeight: imgH);
            var topHalf = image.WithTransform(topTransform, disposeSelf: false);

            var bottomTransform = new CropTransform(
                left: cLeft, right: imgW - 1 - cRight, top: bottomStart, bottom: imgH - 1 - bottomEnd,
                originalWidth: imgW, originalHeight: imgH);
            var bottomHalf = image.WithTransform(bottomTransform, disposeSelf: true);

            return (topHalf, bottomHalf);
        }
    }

    // ------------------------------------------------------------------
    // Xuất PDF / ảnh xem trước dùng chung
    // ------------------------------------------------------------------
    public async Task<string> ExportPdfAsync(IEnumerable<ProcessedImage> images, IProgress<string>? progress = null)
    {
        progress?.Report("Đang xuất file PDF ...");
        var tempDir = Path.Combine(Path.GetTempPath(), AppConfig.TempDirName);
        Directory.CreateDirectory(tempDir);
        var pdfPath = Path.Combine(tempDir, $"scan_{DateTime.Now:yyyyMMddHHmmssfff}.pdf");

        var pdfExporter = new PdfExporter(_scanningContext);
        await pdfExporter.Export(pdfPath, images.ToList());

        return pdfPath;
    }

    public string SavePreviewImage(ProcessedImage image)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), AppConfig.TempDirName);
        Directory.CreateDirectory(tempDir);
        var previewPath = Path.Combine(tempDir, $"preview_{Guid.NewGuid():N}.jpg");
        image.Save(previewPath);
        return previewPath;
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    public void Dispose()
    {
        _scanningContext.Dispose();
    }
}
