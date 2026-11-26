using Net.Codecrete.QrCodeGenerator;

namespace BackThread.App.Services;

internal sealed record AppSelfTestResult(bool Passed, bool NativeAot, string[] ClrModules, int WindowCount,
    int IpcOperations, int QrMatrixSize, string? NativeShellKitVersion, int FluentIcons, string[] MissingResources,
    string? Error = null, string[]? WindowClasses = null);

internal static class DashboardSelfTest
{
    internal static int CheckQr()
    {
        var qr = QrCode.EncodeText("backthread://pair?test=headless", QrCode.Ecc.Medium);
        if (qr.Size < 21 || !qr.GetModule(0, 0) || !qr.GetModule(3, 3) || qr.GetModule(-1, -1))
            throw new InvalidOperationException("Pairing QR matrix is not valid.");
        return qr.Size;
    }
}
