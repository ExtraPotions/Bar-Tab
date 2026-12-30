using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BarTab;

// Lightweight native Windows CNG (bcrypt.dll) SHA-256 + non-optimizable memory wipe.
// Avoids pulling System.Security.Cryptography into the Native AOT binary.
internal static unsafe class NativeCrypto
{
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void ZeroMemory(byte[]? buffer)
    {
        if (buffer is null) return;
        for (int i = 0; i < buffer.Length; i++)
            Volatile.Write(ref buffer[i], 0);
    }

    [DllImport("bcrypt.dll")]
    private static extern int BCryptHash(IntPtr hAlgorithm, byte* pbSecret, int cbSecret, byte* pbInput, int cbInput, byte* pbOutput, int cbOutput);

    private static readonly IntPtr BCRYPT_SHA256_ALG_HANDLE = (IntPtr)0x41;

    // SHA-256 through Windows CNG, as lowercase hex.
    public static string? Sha256Hex(byte[] data)
    {
        byte* hash = stackalloc byte[32];
        int status;
        fixed (byte* p = data)
            status = BCryptHash(BCRYPT_SHA256_ALG_HANDLE, null, 0, p, data.Length, hash, 32);
        if (status != 0) return null;
        return Convert.ToHexStringLower(new ReadOnlySpan<byte>(hash, 32));
    }
}
