using System.Diagnostics;
using JoyConEsp.Companion.Core.Simulation;

namespace JoyConEsp.Companion.Core.Tests;

internal static class TestUtil
{
    public static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var sw = Stopwatch.StartNew();
        TimeSpan limit = timeout ?? Generous;
        while (sw.Elapsed < limit)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return condition();
    }

    public static SimulatedDongleOptions FastSim(Func<SimulatedDongleOptions, SimulatedDongleOptions>? tweak = null)
    {
        var o = new SimulatedDongleOptions
        {
            BootDelay = TimeSpan.FromMilliseconds(200),
            BluetoothConnectDelay = TimeSpan.FromMilliseconds(300),
            LogInterval = TimeSpan.FromMilliseconds(250),
        };
        return tweak is null ? o : tweak(o);
    }

    public static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    /// <summary>A raw NTAG215 amiibo dump: UID 04 xx 33 | BCC | 4 bytes, CC at 12, id at 84.</summary>
    public static byte[] RawAmiibo(byte seed = 1, int size = 540)
    {
        byte[] d = new byte[size];
        d[0] = 0x04;
        d[1] = seed;
        d[2] = 0x33;
        d[3] = (byte)(0x88 ^ d[0] ^ d[1] ^ d[2]);
        d[4] = 0xA1;
        d[5] = 0xB2;
        d[6] = 0xC3;
        d[7] = seed;
        if (size >= 16)
        {
            d[12] = 0xF1;
            d[13] = 0x10;
            d[14] = 0xFF;
            d[15] = 0xEE;
        }

        if (size >= 92)
        {
            byte[] id = [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02];
            id.CopyTo(d, 84);
        }

        for (int i = 100; i < size; i++)
        {
            d[i] = (byte)(i * 7);
        }

        return d;
    }

    /// <summary>A decrypted amiitool dump: the CC at byte 4.</summary>
    public static byte[] DecryptedAmiibo()
    {
        byte[] d = new byte[540];
        d[4] = 0xF1;
        d[5] = 0x10;
        d[6] = 0xFF;
        d[7] = 0xEE;
        d[0x1D4] = 0x04;
        d[0x1D5] = 0x11;
        d[0x1D6] = 0x22;
        d[0x1D8] = 0x33;
        d[0x1D9] = 0x44;
        d[0x1DA] = 0x55;
        d[0x1DB] = 0x66;
        return d;
    }

    public static string TempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "JoyConEspTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
