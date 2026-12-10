using System.Diagnostics;

namespace ScanToCopy.Services;

/// <summary>
/// Tuỳ chọn cho 1 lần gửi in, tương ứng các cờ CUPS (lpr -o ...).
/// </summary>
public class PrintJobOptions
{
    /// <summary>"one-sided" (in 1 mặt) hoặc "two-sided-long-edge" (in 2 mặt, đóng gáy cạnh dài - phù hợp giấy A4 dọc).</summary>
    public string Sides { get; init; } = "one-sided";

    /// <summary>Số trang PDF ghép chung vào 1 mặt giấy. 1 = bình thường, 2 = dùng cho ID Card Copy (mặt trước+sau chung 1 tờ).</summary>
    public int NumberUp { get; init; } = 1;

    /// <summary>Thứ tự sắp xếp khi NumberUp > 1. "tblr" = trên xuống dưới, trái qua phải.</summary>
    public string NumberUpLayout { get; init; } = "tblr";

    /// <summary>Co giãn ảnh vừa khít trang/nửa trang. Để false khi muốn in đúng tỉ lệ 1:1 (photocopy thường).</summary>
    public bool FitToPage { get; init; } = false;

    public int Copies { get; init; } = AppConfig.DefaultCopies;

    /// <summary>
    /// Ép in đúng tỉ lệ 100% (không cho máy in tự scale lên/xuống để "vừa
    /// khổ giấy"). Nên bật cho copy thường (NumberUp = 1) để giống bản gốc
    /// nhất; tắt cho ID Card Copy vì ID Card cần FitToPage để ghép 2 mặt
    /// vào chung 1 tờ.
    /// </summary>
    public bool ForceExactScale { get; init; } = true;
}

/// <summary>
/// Gửi lệnh in file PDF tới Canon LBP215 thông qua CUPS (lệnh lpr có sẵn
/// trên mọi macOS).
///
/// ĐIỀU KIỆN TRƯỚC: Canon LBP215 phải được thêm vào System Settings >
/// Printers & Scanners trước, và tên hàng đợi in (queue name) trong CUPS
/// phải khớp với AppConfig.PrinterCupsName. Xem README để lấy đúng tên
/// bằng lệnh: lpstat -p
/// </summary>
public class PrintService
{
    public async Task PrintAsync(string pdfPath, PrintJobOptions options, IProgress<string>? progress = null, CancellationToken cancelToken = default)
    {
        if (!File.Exists(pdfPath))
        {
            throw new FileNotFoundException("Không tìm thấy file PDF để in.", pdfPath);
        }

        cancelToken.ThrowIfCancellationRequested();

        progress?.Report($"Đang gửi lệnh in tới {AppConfig.PrinterCupsName} ...");

        var args = new List<string>
        {
            "-P", AppConfig.PrinterCupsName,
            "-#", options.Copies.ToString(),
        };

        args.Add("-o");
        args.Add($"sides={options.Sides}");

        if (options.NumberUp > 1)
        {
            args.Add("-o");
            args.Add($"number-up={options.NumberUp}");
            args.Add("-o");
            args.Add($"number-up-layout={options.NumberUpLayout}");
        }

        args.Add("-o");
        args.Add(options.FitToPage ? "fit-to-page=true" : "fit-to-page=false");

        if (options.ForceExactScale && !options.FitToPage)
        {
            // Ép cứng không cho driver tự động scale ảnh để "vừa khổ giấy"
            // (nguyên nhân phổ biến khiến bản in to hơn bản gốc 1 chút).
            args.Add("-o");
            args.Add("print-scaling=none");
            args.Add("-o");
            args.Add("scaling=100");
        }

        args.Add(pdfPath);

        var psi = new ProcessStartInfo
        {
            FileName = "lpr",
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Không khởi chạy được lệnh lpr.");

        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Lệnh in thất bại (mã {process.ExitCode}): {stderr}. " +
                $"Kiểm tra tên máy in bằng 'lpstat -p' và cập nhật AppConfig.PrinterCupsName.");
        }

        progress?.Report("Đã gửi lệnh in thành công. Kiểm tra máy in.");
    }

    public async Task<string> ListPrintersAsync()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "lpstat",
            Arguments = "-p",
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Không khởi chạy được lệnh lpstat.");

        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
