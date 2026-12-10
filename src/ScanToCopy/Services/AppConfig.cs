namespace ScanToCopy.Services;

public enum ColorMode
{
    Color,
    Grayscale,
    BlackAndWhite,
}

public enum CopyMode
{
    SimplexToSimplex,
    DuplexToDuplex,
    SimplexToDuplex,
}

/// <summary>Chế độ Book Copy: quét sách đặt trên mặt kính.</summary>
public enum BookPageMode
{
    /// <summary>Không xử lý gì đặc biệt - quét như 1 trang tài liệu bình thường.</summary>
    Off,
    /// <summary>Chỉ lấy trang bên trái của ảnh quét được.</summary>
    LeftPage,
    /// <summary>Chỉ lấy trang bên phải của ảnh quét được.</summary>
    RightPage,
    /// <summary>Quét cả 2 trang đang mở, cho user kéo đường gáy sách rồi tách đôi.</summary>
    FacingPages,
}

/// <summary>Cách xác định vùng crop.</summary>
public enum CropMode
{
    AutoCrop,
    ManualCrop,
}

/// <summary>Hướng gáy sách khi tách đôi Facing Pages.</summary>
public enum SpineOrientation
{
    /// <summary>Gáy nằm ngang - tách trang trên/dưới (sách đặt spine trái-phải trên mặt kính).</summary>
    Horizontal,
    /// <summary>Gáy thẳng đứng - tách trang trái/phải (sách đặt spine trên-dưới trên mặt kính).</summary>
    Vertical,
}

/// <summary>Hướng dịch margin (căn lề nội dung).</summary>
public enum MarginShiftDirection
{
    None,
    Left,
    Right,
}

/// <summary>
/// Toàn bộ thông số calibrate cố định cho máy scan Fujitsu fi-6230dj và
/// máy in Canon LBP215x. Đây là nơi DUY NHẤT bạn cần chỉnh nếu muốn thay
/// đổi chất lượng ảnh / hành vi scan-in mặc định.
/// </summary>
public static class AppConfig
{
    public const string ScannerNameContains = "fi-6230dj";
    public const string PrinterCupsName = "Canon_LBP215";

    public static readonly int[] AvailableDpiOptions = { 150, 200, 300, 600 };
    public const int DefaultDpiIndex = 2;

    public static readonly (string Label, ColorMode Mode)[] ColorModeOptions =
    {
        ("Màu (Color)", ColorMode.Color),
        ("Thang xám (Grayscale)", ColorMode.Grayscale),
        ("Đen trắng (B&W)", ColorMode.BlackAndWhite),
    };
    public const int DefaultColorModeIndex = 0;

    public static readonly (string Label, CopyMode Mode)[] CopyModeOptions =
    {
        ("1 mặt → 1 mặt", CopyMode.SimplexToSimplex),
        ("2 mặt → 2 mặt", CopyMode.DuplexToDuplex),
        ("1 mặt → 2 mặt", CopyMode.SimplexToDuplex),
    };
    public const int DefaultCopyModeIndex = 0;

    public static readonly int[] CopiesOptions = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
    public const int DefaultCopiesIndex = 0;

    public const string PageSizeName = "A4";

    public const bool ExcludeBlankPages = true;
    public const int BlankPageWhiteThreshold = 70;
    public const int BlankPageCoverageThreshold = 25;

    // LƯU Ý: nếu bản in ra bị ĐẬM/TỐI hơn bản gốc, hãy TĂNG Brightness lên
    // (thử +50, rồi +100...) và/hoặc GIẢM Contrast xuống (thử -50).
    public const int Brightness = 0;
    public const int Contrast = 0;

    public const int DefaultCopies = 1;

    public const string TempDirName = "ScanToCopy_Temp";

    public const string IdCardPageSizeName = "A4";
    public const string IdCardNumberUpLayout = "tblr";
    public const bool IdCardFitToPage = true;

    // Auto Crop: ngưỡng phát hiện mép giấy bằng độ sáng (edge detection đơn
    // giản, không dùng AI) - dò dòng/cột nào có tỉ lệ điểm sáng vượt ngưỡng.
    public const byte ContentDetectBrightnessThreshold = 90;
    public const double ContentDetectMinBrightRatio = 0.12;
    public const double ContentDetectMarginMm = 3;

    // ---- Book Copy ----
    public static readonly int[] RotateAngleOptions = { 0, 90, 180, 270 };

    // Vị trí gáy sách mặc định (% chiều rộng vùng crop) khi mới hiện đường
    // kéo lần đầu, trước khi user tự kéo chỉnh lại cho đúng.
    public const double DefaultSpinePositionPercent = 50;

    // Mặc định Horizontal (gáy nằm ngang, tách trang trên/dưới) vì đây là
    // cách phổ biến khi đặt sách lên mặt kính scanner thẳng đứng (portrait).
    // Đổi thành Vertical nếu setup của bạn đặt sách nằm ngang trên kính.
    public const SpineOrientation DefaultSpineOrientation = SpineOrientation.Horizontal;

    public const string BookPageSizeName = "A4";
}
