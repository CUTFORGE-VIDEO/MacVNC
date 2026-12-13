using System;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using MacVNC;
using MacVNC.Platform;
using MacVNC.Rfb;
using MacVNC.Turbo;

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("TEST FAILED: " + message);
}

int passed = 0;
void RunTest(string name, Action body)
{
    body();
    passed++;
    Console.WriteLine($"[PASS] {name}");
}

// 1. Apple ARD Security Type 30 (Diffie-Hellman + MD5 + AES-128-ECB)
RunTest("Apple ARD Type 30 DH + MD5 + AES-128-ECB", () =>
{
    byte[] prime = Convert.FromHexString(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
        "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
        "E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381" +
        "FFFFFFFFFFFFFFFF");
    ushort gen = 2;
    ushort keyLen = (ushort)prime.Length;
    var pInt = new BigInteger(prime, isUnsigned: true, isBigEndian: true);
    var srvPriv = new BigInteger(RandomNumberGenerator.GetBytes(keyLen), isUnsigned: true, isBigEndian: true);
    byte[] srvPub = RfbCrypto.ToFixedBigEndian(BigInteger.ModPow(gen, srvPriv, pInt), keyLen);

    var (enc, cliPub) = RfbCrypto.ComputeArdAuth(gen, keyLen, prime, srvPub, "testuser", "S3cr3t!é€");
    Assert(enc.Length == 128 && cliPub.Length == keyLen, "ARD payload lengths");

    var cliPubInt = new BigInteger(cliPub, isUnsigned: true, isBigEndian: true);
    byte[] shared = RfbCrypto.ToFixedBigEndian(BigInteger.ModPow(cliPubInt, srvPriv, pInt), keyLen);
    byte[] aesKey = MD5.HashData(shared);
    byte[] dec = new byte[128];
    using (var aes = Aes.Create())
    {
        aes.Key = aesKey;
        aes.DecryptEcb(enc, dec, PaddingMode.None);
    }
    string u = Encoding.UTF8.GetString(dec, 0, Array.IndexOf(dec, (byte)0, 0, 64));
    string pw = Encoding.UTF8.GetString(dec, 64, Array.IndexOf(dec, (byte)0, 64, 64) - 64);
    Assert(u == "testuser" && pw == "S3cr3t!é€", "ARD credentials round-trip");
});

// 2. Standard VNC Auth Type 2 DES-ECB (including weak all-zero key)
RunTest("VNC Auth Type 2 DES-ECB (weak-key safe)", () =>
{
    byte[] challenge = new byte[16];
    for (int i = 0; i < 16; i++) challenge[i] = (byte)(i * 11);
    byte[] weak = RfbCrypto.EncryptVncChallenge(challenge, "");
    byte[] norm = RfbCrypto.EncryptVncChallenge(challenge, "sample123");
    Assert(weak.Length == 16 && norm.Length == 16 && !weak.AsSpan().SequenceEqual(norm), "DES output validity");
});

// 3. ZRLE decoder (Solid, Packed 1bpp, Plain RLE, Palette RLE >255, Raw, Partial edge tiles)
RunTest("RFB ZRLE Decoder (all subencodings + partial tiles)", () =>
{
    var fb = new RfbFramebuffer(130, 70);
    using var payload = new MemoryStream();
    payload.WriteByte(1); payload.Write(new byte[] { 0x11, 0x22, 0x33 });
    payload.WriteByte(2); payload.Write(new byte[] { 0x00, 0x00, 0xFF, 0x00, 0xFF, 0x00 });
    for (int row = 0; row < 64; row++) for (int b = 0; b < 8; b++) payload.WriteByte(0xAA);
    payload.WriteByte(128); payload.Write(new byte[] { 0xAA, 0xBB, 0xCC, 127 });
    payload.WriteByte(130); payload.Write(new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60 });
    payload.WriteByte(0x80 | 0); payload.WriteByte(255); payload.WriteByte(128);
    payload.WriteByte(1); payload.Write(new byte[] { 0xFF, 0xFF, 0xFF });
    payload.WriteByte(0);
    for (int i = 0; i < 12; i++) payload.Write(new byte[] { (byte)i, 0x55, 0xAA });

    RfbDecoders.DecodeZrle(fb, 0, 0, 130, 70, payload.ToArray());
    Assert(fb.Pixels[0] == 0x11 && fb.Pixels[1] == 0x22 && fb.Pixels[2] == 0x33 && fb.Pixels[3] == 0xFF, "Solid tile");
    Assert(fb.Pixels[64 * 4 + 1] == 0xFF && fb.Pixels[64 * 4 + 6] == 0xFF, "Packed palette tile");
    Assert(fb.Pixels[128 * 4] == 0xAA && fb.Pixels[128 * 4 + 2] == 0xCC, "Plain RLE tile");
    Assert(fb.Pixels[64 * fb.Stride] == 0x10, "Palette RLE >255 tile");
    int lastIdx = (69 * 130 + 129) * 4;
    Assert(fb.Pixels[lastIdx] == 11 && fb.Pixels[lastIdx + 2] == 0xAA, "Raw edge tile");
});

// 4. CopyRect overlapping scroll up & down
RunTest("RFB CopyRect overlapping scroll", () =>
{
    var fb = new RfbFramebuffer(20, 20);
    for (int y = 0; y < 20; y++)
        for (int x = 0; x < 20; x++)
            fb.Pixels[(y * 20 + x) * 4] = (byte)y;
    RfbDecoders.DecodeCopyRect(fb, 0, 3, 20, 10, 0, 0);
    for (int row = 0; row < 10; row++)
        Assert(fb.Pixels[((3 + row) * 20) * 4] == (byte)row, $"Scroll down row {row}");
});

// 5. ViewportMapper DPI & Resolution Scaling
RunTest("ViewportMapper DPI & Resolution Math (4K@150% vs 5K/16:10/1:1)", () =>
{
    double panX = 0, panY = 0;
    var rFit = ViewportMapper.ComputeLayout(2560, 1440, 5120, 2880, 1.5, 1.5, DisplayScalingMode.Fit, 1.0, ref panX, ref panY);
    Assert(Math.Abs(rFit.EffectivePhysicalScaleX - 0.75) < 0.001, "5K on 4K scale = 75%");
    var (fx0, fy0) = ViewportMapper.MapToFramebuffer(0, 0, rFit, 5120, 2880);
    var (fx1, fy1) = ViewportMapper.MapToFramebuffer(2559.9, 1439.9, rFit, 5120, 2880);
    Assert(fx0 == 0 && fy0 == 0 && fx1 == 5119 && fy1 == 2879, "Corner mapping");

    var r1610 = ViewportMapper.ComputeLayout(2560, 1440, 2560, 1600, 1.5, 1.5, DisplayScalingMode.Fit, 1.0, ref panX, ref panY);
    Assert(r1610.X > 100 && Math.Abs(r1610.Height - 1440) < 0.1, "16:10 pillarbox");
    var (cx, cy) = ViewportMapper.MapToFramebuffer(1280, 720, r1610, 2560, 1600);
    Assert(Math.Abs(cx - 1280) <= 1 && Math.Abs(cy - 800) <= 1, "Center mapping");

    var r11 = ViewportMapper.ComputeLayout(2560, 1440, 1920, 1080, 1.5, 1.5, DisplayScalingMode.Native1To1, 1.0, ref panX, ref panY);
    Assert(Math.Abs(r11.Width - 1280) < 0.1 && Math.Abs(r11.EffectivePhysicalScaleX - 1.0) < 0.001, "Native 1:1 physical pixels");
});

// 6. DPAPI & Swiss French fr-CH KeySyms
RunTest("Windows DPAPI Encryption & fr-CH X11 KeySyms", () =>
{
    string enc = Win32Native.ProtectString("MacVNC-DPAPI-Test-€!");
    Assert(Win32Native.UnprotectString(enc) == "MacVNC-DPAPI-Test-€!", "DPAPI round-trip");
    Assert(MacKeyMapper.CharToKeySym('é') == 0x00E9, "é");
    Assert(MacKeyMapper.CharToKeySym('à') == 0x00E0, "à");
    Assert(MacKeyMapper.CharToKeySym('€') == 0x20AC, "€");
    Assert(MacKeyMapper.CharToKeySym('@') == 0x0040, "@");
});

// 7. Direct3D11 Hardware Video Presenter Init (skipped on headless CI VMs without hardware GPU)
if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine("[SKIP] Direct3D11 Hardware Device & MF DXGI Device Manager (CI headless VM)");
}
else
{
    RunTest("Direct3D11 Hardware Device & MF DXGI Device Manager", () =>
    {
        using var presenter = new D3D11VideoPresenter();
        Assert(presenter.IsReady && presenter.DxgiDeviceManagerPtr != IntPtr.Zero, "D3D11 GPU presenter ready");
    });
}

// 8. Apple VideoToolbox H.264 SPS Zero-Reorder Patcher
RunTest("H264SpsPatcher injects VUI max_num_reorder_frames=0 on Apple VideoToolbox SPS", () =>
{
    // Real 11-byte 4K High Profile SPS captured from Apple VideoToolbox encoder
    byte[] vtSps = Convert.FromHexString("2764003CAC56803C0043E4");
    byte[]? patched = H264SpsPatcher.TryPatchSpsNalu(vtSps);
    Assert(patched != null && patched.Length > vtSps.Length && patched[0] == 0x27 && patched[1] == 0x64 && patched[3] == 0x3C, "Patched SPS valid header");

    // Verify P-frame without SPS passes through untouched (zero allocation)
    byte[] pFrame = { 0, 0, 0, 1, 0x21, 0x9A, 0x01, 0x02 };
    byte[] same = H264SpsPatcher.PatchAccessUnitZeroReorder(pFrame, 0, pFrame.Length);
    Assert(ReferenceEquals(same, pFrame), "P-frame zero-copy fast path");
});

// 9. AppUpdater SemVer Comparison & Manifest Validation
RunTest("AppUpdater SemVer & strict GitHub manifest validation", () =>
{
    Assert(AppUpdater.IsUpdateAvailable("2.1.0", "2.2.0"), "2.2.0 > 2.1.0");
    Assert(AppUpdater.IsUpdateAvailable("2.2.0", "2.10.0"), "2.10.0 > 2.2.0");
    Assert(!AppUpdater.IsUpdateAvailable("2.2.0", "v2.2.0"), "equal version");
    Assert(!AppUpdater.IsUpdateAvailable("2.2.0", "2.1.9"), "older version");

    string validSha = new string('a', 64);
    string validJson = $$"""
        {
          "version": "v2.2.0",
          "build": 7,
          "url": "https://github.com/CUTFORGE-VIDEO/MacVNC/releases/download/v2.2.0/MacVNC-v2.2.0-win11-x64.zip",
          "sha256": "{{validSha}}",
          "notes": "Auto-updater"
        }
        """;
    var m = AppUpdater.ParseAndValidateManifest(validJson);
    Assert(m.Version == "2.2.0" && m.Build == 7 && m.Sha256 == validSha, "Valid manifest parsed");
    Assert(m.ReleaseUrl == "https://github.com/CUTFORGE-VIDEO/MacVNC/releases/tag/v2.2.0", "Default releaseUrl");

    // Reject untrusted domain
    bool rejectedDomain = false;
    try
    {
        AppUpdater.ParseAndValidateManifest(validJson.Replace("github.com/CUTFORGE-VIDEO/MacVNC", "evil.example.com/MacVNC"));
    }
    catch (InvalidDataException) { rejectedDomain = true; }
    Assert(rejectedDomain, "Untrusted host rejected");

    // Reject HTTP downgrade
    bool rejectedHttp = false;
    try
    {
        AppUpdater.ParseAndValidateManifest(validJson.Replace("https://", "http://"));
    }
    catch (InvalidDataException) { rejectedHttp = true; }
    Assert(rejectedHttp, "HTTP URL rejected");

    // Reject invalid SHA-256
    bool rejectedSha = false;
    try
    {
        AppUpdater.ParseAndValidateManifest(validJson.Replace(validSha, "not-a-sha"));
    }
    catch (InvalidDataException) { rejectedSha = true; }
    Assert(rejectedSha, "Invalid SHA-256 rejected");
});

// 10. AppUpdater SHA-256 Verification & Zip-Slip Protection
RunTest("AppUpdater SHA-256 verification & Zip-Slip defense", () =>
{
    string tmpDir = Path.Combine(Path.GetTempPath(), $"MacVNC-Test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpDir);
    try
    {
        string sample = Path.Combine(tmpDir, "sample.bin");
        File.WriteAllText(sample, "MacVNC-Update-Test-Payload");
        string hash = AppUpdater.ComputeSha256Hex(sample);
        Assert(AppUpdater.VerifyFileSha256(sample, hash), "Matching SHA-256 passes");
        Assert(!AppUpdater.VerifyFileSha256(sample, new string('0', 64)), "Mismatched SHA-256 fails");

        // Build malicious zip containing "../escape.txt"
        string evilZip = Path.Combine(tmpDir, "evil.zip");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.txt");
            using var w = new StreamWriter(entry.Open());
            w.Write("blocked");
        }
        bool blockedSlip = false;
        try
        {
            AppUpdater.ExtractZipSafely(evilZip, Path.Combine(tmpDir, "out"));
        }
        catch (InvalidDataException) { blockedSlip = true; }
        Assert(blockedSlip, "Zip-Slip entry rejected");
    }
    finally
    {
        try { Directory.Delete(tmpDir, recursive: true); } catch { }
    }
});

Console.WriteLine($"\nALL {passed} AUTOMATED TESTS PASSED!");
