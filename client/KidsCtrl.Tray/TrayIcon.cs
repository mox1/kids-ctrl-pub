using static KidsCtrl.Tray.Win32;

namespace KidsCtrl.Tray;

/// <summary>The KidsCtrl logo: client/Common/kidsctrl.ico, embedded in the program (made by branding/make-assets.sh).</summary>
public static class TrayIcon
{
    static readonly byte[] Ico = Read();

    static byte[] Read()
    {
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("kidsctrl.ico")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>An icon handle <paramref name="size"/> pixels square, from the .ico file's nearest image. The caller destroys it.</summary>
    public static IntPtr Create(int size)
    {
        // The .ico header: 6 bytes, then 16 per image (width, height, ..., byte count at 8, offset at 12). Width 0 is 256.
        int count = BitConverter.ToUInt16(Ico, 4), best = 0, bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int width = Ico[6 + 16 * i] is 0 ? 256 : Ico[6 + 16 * i];
            // A bigger image scales down better than a smaller one scales up.
            int score = width >= size ? width - size : (size - width) * 100;
            if (score < bestScore) (best, bestScore) = (i, score);
        }
        int entry = 6 + 16 * best, length = BitConverter.ToInt32(Ico, entry + 8), offset = BitConverter.ToInt32(Ico, entry + 12);
        return CreateIconFromResourceEx(Ico[offset..(offset + length)], (uint)length, true, 0x00030000, size, size, 0);
    }
}
