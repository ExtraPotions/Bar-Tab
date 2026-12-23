using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BarTab;

// Lightweight native Windows CNG (bcrypt.dll) AES-256-GCM decryption + non-optimizable memory wipe.
// Avoids pulling System.Security.Cryptography into the Native AOT binary.
internal static unsafe class NativeCrypto
{
    private const uint BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO_VERSION = 1;

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    public static void ZeroMemory(byte[]? buffer)
    {
        if (buffer is null) return;
        for (int i = 0; i < buffer.Length; i++)
            Volatile.Write(ref buffer[i], 0);
    }

    public static byte[]? DecryptAesGcm(byte[] key, byte[] nonce, byte[] ciphertext, byte[] tag)
    {
        IntPtr alg = IntPtr.Zero, hKey = IntPtr.Zero;
        try
        {
            if (BCryptOpenAlgorithmProvider(out alg, "AES", null, 0) != 0) return null;
            byte[] mode = System.Text.Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            if (BCryptSetProperty(alg, "ChainingMode", mode, mode.Length, 0) != 0) return null;
            if (BCryptGenerateSymmetricKey(alg, out hKey, IntPtr.Zero, 0, key, key.Length, 0) != 0) return null;

            byte[] plain = new byte[ciphertext.Length];
            fixed (byte* pNonce = nonce)
            fixed (byte* pTag = tag)
            fixed (byte* pCipher = ciphertext)
            fixed (byte* pPlain = plain)
            {
                var info = new BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
                {
                    cbSize = sizeof(BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO),
                    dwInfoVersion = BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO_VERSION,
                    pbNonce = pNonce,
                    cbNonce = nonce.Length,
                    pbTag = pTag,
                    cbTag = tag.Length,
                };
                int status = BCryptDecrypt(hKey, pCipher, ciphertext.Length, &info, null, 0, pPlain, plain.Length, out int written, 0);
                if (status != 0)
                {
                    ZeroMemory(plain);
                    return null;
                }
                if (written == plain.Length) return plain;
                byte[] trimmed = new byte[written];
                Buffer.BlockCopy(plain, 0, trimmed, 0, written);
                ZeroMemory(plain);
                return trimmed;
            }
        }
        finally
        {
            if (hKey != IntPtr.Zero) BCryptDestroyKey(hKey);
            if (alg != IntPtr.Zero) BCryptCloseAlgorithmProvider(alg, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO
    {
        public int cbSize;
        public uint dwInfoVersion;
        public byte* pbNonce;
        public int cbNonce;
        public byte* pbAuthData;
        public int cbAuthData;
        public byte* pbTag;
        public int cbTag;
        public byte* pbMacContext;
        public int cbMacContext;
        public int cbAAD;
        public ulong cbData;
        public uint dwFlags;
    }

    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptOpenAlgorithmProvider(out IntPtr phAlgorithm, string pszAlgId, string? pszImplementation, uint dwFlags);

    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptSetProperty(IntPtr hObject, string pszProperty, byte[] pbInput, int cbInput, uint dwFlags);

    [DllImport("bcrypt.dll")]
    private static extern int BCryptGenerateSymmetricKey(IntPtr hAlgorithm, out IntPtr phKey, IntPtr pbKeyObject, int cbKeyObject, byte[] pbSecret, int cbSecret, uint dwFlags);

    [DllImport("bcrypt.dll")]
    private static extern int BCryptDecrypt(IntPtr hKey, byte* pbInput, int cbInput, BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO* pPaddingInfo,
        byte* pbIV, int cbIV, byte* pbOutput, int cbOutput, out int pcbResult, uint dwFlags);

    [DllImport("bcrypt.dll")]
    private static extern int BCryptDestroyKey(IntPtr hKey);

    [DllImport("bcrypt.dll")]
    private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlgorithm, uint dwFlags);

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
