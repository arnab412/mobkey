using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace MobKeyCompanion
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
            {
                return RunSelfTest();
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "MobKeyCompanionSingleInstanceMutex", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("MobKey Companion is already running in the Windows System Tray.",
                        "MobKey", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                string rootDir = FindLegacyRoot();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var ctx = new TrayAppContext(rootDir))
                {
                    Application.Run(ctx);
                }
            }
            return 0;
        }

        private static int RunSelfTest()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "mobkey-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                // 1. SecurityManager
                var sec = new SecurityManager();
                string pin1 = sec.CurrentPin;
                Assert(pin1 != null && pin1.Length == 6 && pin1.All(char.IsDigit), "Initial PIN must be 6 digits");

                string wrongPin = pin1 == "000000" ? "999999" : "000000";
                for (int i = 1; i <= 4; i++)
                {
                    var bad = sec.VerifyPin("ws:test", wrongPin);
                    Assert(bad.Status == AuthStatus.BadPin && bad.Detail == (byte)(5 - i),
                        "Expected BadPin with remaining attempts " + (5 - i));
                }

                var locked = sec.VerifyPin("ws:test", wrongPin);
                Assert(locked.Status == AuthStatus.LockedOut && locked.Detail == 30,
                    "Expected LockedOut on 5th failed attempt");

                var stillLocked = sec.VerifyPin("ws:test", pin1);
                Assert(stillLocked.Status == AuthStatus.LockedOut,
                    "Expected LockedOut even with valid PIN during lockout");

                var otherClient = sec.VerifyPin("ws:other", pin1);
                Assert(otherClient.Success && otherClient.Status == AuthStatus.Ok && otherClient.Detail == 0,
                    "Expected valid PIN on separate client to succeed");

                string rotatedEventPin = null;
                sec.PinChanged += p => rotatedEventPin = p;
                string pin2 = sec.RotatePin();
                Assert(pin2 != null && pin2.Length == 6 && pin2.All(char.IsDigit) && rotatedEventPin == pin2,
                    "RotatePin must produce a 6-digit PIN and notify PinChanged");
                Assert(sec.VerifyPin("ws:test", pin2).Status == AuthStatus.Ok,
                    "RotatePin must clear prior lockout state");

                // 1b. SecurityManager Trusted Devices persistence, constant-time token verification, lockout, and revocation
                string trustPath = Path.Combine(tempDir, "trusted-devices.json");
                var secTrust = new SecurityManager(trustPath);
                string sid1 = secTrust.ServerId;
                Assert(!string.IsNullOrEmpty(sid1) && sid1.Length == 16, "ServerId must be 16 hex chars");
                byte[] authStatusPkt = secTrust.BuildAuthStatusPacket(AuthStatus.NeedPin, 0);
                Assert(authStatusPkt.Length == 11 && authStatusPkt[0] == 0x80 && authStatusPkt[1] == 0x00,
                    "BuildAuthStatusPacket must emit 11 bytes with 8-byte ServerId");

                Assert(SecurityManager.SanitizeDeviceName("My\r\nPhone|Test\0") == "My  Phone Test",
                    "SanitizeDeviceName must strip unsafe chars");

                TrustedDeviceInfo dev1;
                byte[] tok1 = secTrust.IssueTrustToken("Pixel 8", "Wi-Fi", "192.168.1.25", out dev1);
                Assert(tok1 != null && tok1.Length == 16 && dev1 != null && dev1.Name == "Pixel 8",
                    "IssueTrustToken must issue 16-byte token");
                Assert(secTrust.GetTrustedDevices().Count == 1, "Trusted device list must contain 1 device");

                // Verify valid token
                TrustedDeviceInfo matched;
                var tokOk = secTrust.VerifyTrustToken("ws:192.168.1.25", tok1, "Pixel 8 Pro", "BT PAN", "192.168.44.5", out matched);
                Assert(tokOk.Success && tokOk.Status == AuthStatus.Ok && tokOk.Detail == 1 && matched != null &&
                       matched.Name == "Pixel 8 Pro" && matched.LastTransport == "BT PAN",
                    "VerifyTrustToken must succeed and update metadata");

                // Verify persistence across reload
                var secReloaded = new SecurityManager(trustPath);
                Assert(secReloaded.ServerId == sid1 && secReloaded.GetTrustedDevices().Count == 1,
                    "Reloaded SecurityManager must preserve ServerId and trusted devices");
                TrustedDeviceInfo reloadedMatch;
                Assert(secReloaded.VerifyTrustToken("ble:dev1", tok1, null, "BLE", "ble1", out reloadedMatch).Success,
                    "Reloaded SecurityManager must accept previously issued token");

                // Verify bad token lockout (5 attempts)
                byte[] badTok = new byte[16];
                badTok[0] = 0xAA;
                for (int i = 1; i <= 4; i++)
                {
                    TrustedDeviceInfo none;
                    var badRes = secReloaded.VerifyTrustToken("ws:attacker", badTok, null, "Wi-Fi", "10.0.0.9", out none);
                    Assert(badRes.Status == AuthStatus.NeedPin && badRes.Detail == 1,
                        "Failed token attempt must return NeedPin with detail=1");
                }
                TrustedDeviceInfo noneLock;
                var tokLocked = secReloaded.VerifyTrustToken("ws:attacker", badTok, null, "Wi-Fi", "10.0.0.9", out noneLock);
                Assert(tokLocked.Status == AuthStatus.LockedOut, "5th failed token attempt must trigger LockedOut");
                TrustedDeviceInfo validDuringLock;
                Assert(secReloaded.VerifyTrustToken("ws:attacker", tok1, null, "Wi-Fi", "10.0.0.9", out validDuringLock).Status == AuthStatus.LockedOut,
                    "Valid token must still be LockedOut during lockout window");

                // Revocation
                Assert(secReloaded.RevokeTrustedDevice(dev1.Id), "RevokeTrustedDevice must return true");
                Assert(secReloaded.GetTrustedDevices().Count == 0, "Trusted devices must be empty after revoke");
                TrustedDeviceInfo afterRevoke;
                Assert(!secReloaded.VerifyTrustToken("ws:clean", tok1, null, "Wi-Fi", "192.168.1.25", out afterRevoke).Success,
                    "Revoked token must be rejected");
                TrustedDeviceInfo dev2;
                secReloaded.IssueTrustToken("Tablet", "Wi-Fi", "192.168.1.30", out dev2);
                Assert(secReloaded.RevokeAllTrustedDevices() == 1 && secReloaded.GetTrustedDevices().Count == 0,
                    "RevokeAllTrustedDevices must clear all devices");

                // Surrogate-safe name truncation & MaxTrustedDevices (64) cap
                string withSurrogateAt63 = new string('a', 63) + "\uD83D\uDCF1";
                string sanitizedSurrogate = SecurityManager.SanitizeDeviceName(withSurrogateAt63);
                Assert(sanitizedSurrogate.Length == 63 && !char.IsHighSurrogate(sanitizedSurrogate[sanitizedSurrogate.Length - 1]),
                    "SanitizeDeviceName must not split surrogate pair");

                for (int i = 0; i < 66; i++)
                {
                    TrustedDeviceInfo capDev;
                    secReloaded.IssueTrustToken("Dev" + i, "Wi-Fi", "10.0.0." + i, out capDev);
                }
                Assert(secReloaded.GetTrustedDevices().Count == 64, "Trusted device store must cap at 64 entries");
                secReloaded.RevokeAllTrustedDevices();

                // Corrupt JSON recovery
                string corruptPath = Path.Combine(tempDir, "corrupt-trust.json");
                File.WriteAllText(corruptPath, "{ not valid json", Encoding.UTF8);
                var secCorrupt = new SecurityManager(corruptPath);
                Assert(!string.IsNullOrEmpty(secCorrupt.ServerId) && secCorrupt.ServerId.Length == 16 &&
                       secCorrupt.GetTrustedDevices().Count == 0,
                    "Corrupt trust store must cleanly reinitialize");

                // 1c. Embedded MobKey.ico & Win32 Exe Icon check
                using (var appIcon = TrayAppContext.LoadAppIcon())
                {
                    Assert(appIcon != null && appIcon.Width > 0 && appIcon.Height > 0,
                        "Embedded mobkey.ico resource must load cleanly");
                }
                string selfExe = Assembly.GetExecutingAssembly().Location;
                using (var exeIcon = Icon.ExtractAssociatedIcon(selfExe))
                {
                    Assert(exeIcon != null && exeIcon.Width > 0, "MobKey.exe must have an associated Win32 icon");
                }

                // 2. CertManager
                string fp1;
                bool changed1 = CertManager.EnsureCertificates(tempDir, out fp1);
                Assert(changed1 && !string.IsNullOrEmpty(fp1), "First EnsureCertificates must generate certs");

                string caCrtPath = Path.Combine(tempDir, "mobkey-ca.crt");
                string serverPfxPath = Path.Combine(tempDir, "server.pfx");
                Assert(File.Exists(caCrtPath) && File.Exists(serverPfxPath), "Cert files must exist");

                using (var caCert = new X509Certificate2(caCrtPath))
                using (var leafCert = new X509Certificate2(serverPfxPath, CertManager.ServerPfxPassword, X509KeyStorageFlags.Exportable))
                {
                    Assert(caCert.Subject.Contains("CN=MobKey Local Root CA"), "CA subject mismatch");
                    var bc = caCert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
                    Assert(bc != null && bc.CertificateAuthority, "CA basic constraints must mark CA=true");

                    Assert(leafCert.HasPrivateKey, "Server PFX must contain private key");
                    Assert(string.Equals(leafCert.Issuer, caCert.Subject, StringComparison.Ordinal), "Leaf issuer must match CA");
                    Assert((leafCert.NotAfter - leafCert.NotBefore).TotalDays <= 398.0, "Leaf validity must be <= 398 days");

                    var eku = leafCert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
                    Assert(eku != null && eku.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1"),
                        "Leaf cert must include Server Authentication EKU");

                    var sanExt = leafCert.Extensions.Cast<X509Extension>().FirstOrDefault(e => e.Oid != null && e.Oid.Value == "2.5.29.17");
                    Assert(sanExt != null, "Leaf cert must include SAN extension");
                    string sanText = sanExt.Format(false);
                    Assert(sanText.Contains("127.0.0.1") && sanText.IndexOf("localhost", StringComparison.OrdinalIgnoreCase) >= 0,
                        "SAN must include 127.0.0.1 and localhost");
                }

                string fp2;
                bool changed2 = CertManager.EnsureCertificates(tempDir, out fp2);
                Assert(!changed2 && fp2 == fp1, "Second EnsureCertificates call must reuse existing certs");

                // 3. QrCode (short V2 URL + longer V7+ URL)
                VerifyQr("https://192.168.1.10:8443/");
                VerifyQr("https://192.168.1.10:8443/setup?token=" + new string('a', 140));
                using (var bmp = QrCode.RenderBitmap("https://192.168.1.10:8443/", 190))
                {
                    Assert(bmp != null && bmp.Width > 0 && bmp.Width == bmp.Height, "QR bitmap must be non-empty square");
                }

                // 4. BleGattServer WinRT buffer & adapter checks (non-destructive)
                byte[] emptyRoundTrip = BleGattServer.ToBytes(BleGattServer.ToBuffer(new byte[0]));
                Assert(emptyRoundTrip.Length == 0, "Empty WinRT IBuffer round-trip failed");

                byte[] sample = new byte[] { 0x80, 0x01, 0x00, 0xAB, 0xFF };
                byte[] roundTrip = BleGattServer.ToBytes(BleGattServer.ToBuffer(sample));
                Assert(roundTrip.Length == sample.Length && sample.SequenceEqual(roundTrip), "WinRT DataWriter/DataReader round-trip failed");

                string bleSummary;
                bool blePeripheral;
                bool bleRadioOn;
                using (var ble = new BleGattServer(sec))
                {
                    ble.StartAsync().GetAwaiter().GetResult();
                    bleSummary = ble.StatusSummary;
                    blePeripheral = ble.IsPeripheralSupported;
                    bleRadioOn = ble.IsRadioOn;
                }

                // Safe malformed packet checks (no SendInput triggered)
                InputInjector.ExecutePacket(null);
                InputInjector.ExecutePacket(new byte[0]);
                InputInjector.ExecutePacket(new byte[] { 0x01 });
                InputInjector.ExecutePacket(new byte[] { 0x07 });

                // 5. MousePacer & Key Combination unit tests (no live SendInput)
                VerifyMousePacer();
                VerifyKeyCombinations();
                VerifyGamepadPackets();

                // 6. Embedded web assets & in-process LocalWebServer (HTTP/HTTPS/WSS/PIN) tests
                VerifyEmbeddedWebAndLocalServer(tempDir, sec);

                Console.WriteLine(string.Format(
                    "SELF-TEST OK | PIN={0} | CA_FP={1} | BLE(radio={2}, peripheral={3}): {4}",
                    pin2, fp1, bleRadioOn, blePeripheral, bleSummary));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("SELF-TEST FAILED: " + ex);
                return 1;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
                catch
                {
                }
            }
        }

        private static void VerifyMousePacer()
        {
            // Defaults and clamping
            var defPacer = new MousePacer();
            Assert(defPacer.SmoothingPct == 55, "Default MousePacer smoothing must be 55");
            Assert(!defPacer.HasPending, "Fresh MousePacer must have no pending motion");
            Assert(MousePacer.ClampSmoothing(-5) == 0, "ClampSmoothing negative must clamp to 0");
            Assert(MousePacer.ClampSmoothing(0) == 0, "ClampSmoothing 0 failed");
            Assert(MousePacer.ClampSmoothing(55) == 55, "ClampSmoothing 55 failed");
            Assert(MousePacer.ClampSmoothing(100) == 100, "ClampSmoothing 100 failed");
            Assert(MousePacer.ClampSmoothing(255) == 100, "ClampSmoothing >100 must clamp to 100");

            // Single move exact delta conservation (zero drift, zero overshoot) across smoothing levels
            int[] singleSmoothings = new[] { 1, 55, 100 };
            int[,] singleVectors = new int[,]
            {
                { 24, -15 },
                { -37, 19 },
                { 1, 0 },
                { 0, -1 },
                { 2, -3 },
                { 120, -95 }
            };
            for (int si = 0; si < singleSmoothings.Length; si++)
            {
                int sm = singleSmoothings[si];
                for (int vi = 0; vi < singleVectors.GetLength(0); vi++)
                {
                    int dx = singleVectors[vi, 0];
                    int dy = singleVectors[vi, 1];
                    var p = new MousePacer(sm);
                    p.Enqueue(dx, dy);

                    int sumX = 0;
                    int sumY = 0;
                    int ticks = 0;
                    while (p.HasPending && ticks < 500)
                    {
                        int ex, ey;
                        p.Step(3.0, out ex, out ey);
                        if (dx > 0) Assert(ex >= 0 && sumX + ex <= dx, "Overshoot on positive X");
                        else if (dx < 0) Assert(ex <= 0 && sumX + ex >= dx, "Overshoot on negative X");
                        else Assert(ex == 0, "Unexpected X emission when dx=0");

                        if (dy > 0) Assert(ey >= 0 && sumY + ey <= dy, "Overshoot on positive Y");
                        else if (dy < 0) Assert(ey <= 0 && sumY + ey >= dy, "Overshoot on negative Y");
                        else Assert(ey == 0, "Unexpected Y emission when dy=0");

                        sumX += ex;
                        sumY += ey;
                        ticks++;
                    }
                    Assert(!p.HasPending, "MousePacer failed to drain single vector");
                    Assert(sumX == dx && sumY == dy, string.Format("Drift on single ({0},{1}) at sm={2}: got ({3},{4})", dx, dy, sm, sumX, sumY));
                    Assert(p.FracX == 0.0 && p.FracY == 0.0, "Fractional accumulators must be 0 after drain");
                }
            }

            // Bounded smooth step sizing when smoothing > 0
            var p20 = new MousePacer(20);
            var p55 = new MousePacer(55);
            var p90 = new MousePacer(90);
            p20.Enqueue(100, -80);
            p55.Enqueue(100, -80);
            p90.Enqueue(100, -80);
            int ex20, ey20, ex55, ey55, ex90, ey90;
            p20.Step(3.0, out ex20, out ey20);
            p55.Step(3.0, out ex55, out ey55);
            p90.Step(3.0, out ex90, out ey90);
            Assert(ex55 > 0 && ex55 < 40 && ey55 < 0 && ey55 > -40, "Initial smoothed step must be bounded");
            Assert(ex20 > ex55 && ex55 > ex90 && ex90 > 0, "Higher smoothing must yield smaller initial micro-steps");
            Assert(p55.HasPending, "Large burst must remain pending after first smooth step");

            // Large dt spike clamping
            var pSpike = new MousePacer(55);
            pSpike.Enqueue(100, 0);
            int exSpike, eySpike;
            pSpike.Step(500.0, out exSpike, out eySpike);
            Assert(exSpike > 0 && exSpike < 100 && pSpike.HasPending, "Large dt spike must stay bounded");

            // Clumped burst inputs + mid-drain bursts + deterministic random reversals
            var pBurst = new MousePacer(55);
            pBurst.Enqueue(18, -12);
            pBurst.Enqueue(22, -8);
            pBurst.Enqueue(15, -5);
            pBurst.Enqueue(-4, 2); // net (51, -23)
            int bSumX = 0;
            int bSumY = 0;
            for (int i = 0; i < 4; i++)
            {
                int ex, ey;
                pBurst.Step(3.0, out ex, out ey);
                bSumX += ex;
                bSumY += ey;
            }
            pBurst.Enqueue(30, 14);
            pBurst.Enqueue(-12, 9); // total net (69, 0)
            int bGuard = 0;
            while (pBurst.HasPending && bGuard < 500)
            {
                int ex, ey;
                pBurst.Step(3.0, out ex, out ey);
                bSumX += ex;
                bSumY += ey;
                bGuard++;
            }
            Assert(!pBurst.HasPending && bSumX == 69 && bSumY == 0,
                string.Format("Clumped burst drift: expected (69,0), got ({0},{1})", bSumX, bSumY));

            // Deterministic pseudo-random sequence of clumped inputs & reversals
            int[] randSmoothings = new[] { 15, 55, 95 };
            for (int ri = 0; ri < randSmoothings.Length; ri++)
            {
                var pRand = new MousePacer(randSmoothings[ri]);
                uint rng = 0x13579BDFu;
                long expectedX = 0;
                long expectedY = 0;
                long actualX = 0;
                long actualY = 0;

                for (int burst = 0; burst < 100; burst++)
                {
                    int count = 1 + (int)(burst % 4);
                    for (int k = 0; k < count; k++)
                    {
                        rng = unchecked(rng * 1664525u + 1013904223u);
                        int dx = (int)((rng >> 16) % 81) - 40;
                        rng = unchecked(rng * 1664525u + 1013904223u);
                        int dy = (int)((rng >> 16) % 81) - 40;
                        pRand.Enqueue(dx, dy);
                        expectedX += dx;
                        expectedY += dy;
                    }

                    int steps = 1 + (burst % 5);
                    for (int s = 0; s < steps; s++)
                    {
                        int ex, ey;
                        pRand.Step(2.5 + (s % 2), out ex, out ey);
                        actualX += ex;
                        actualY += ey;
                    }
                }

                int drainGuard = 0;
                while (pRand.HasPending && drainGuard < 1000)
                {
                    int ex, ey;
                    pRand.Step(3.0, out ex, out ey);
                    actualX += ex;
                    actualY += ey;
                    drainGuard++;
                }
                Assert(!pRand.HasPending && actualX == expectedX && actualY == expectedY,
                    string.Format("Burst sequence drift at sm={0}: expected ({1},{2}), got ({3},{4})",
                        randSmoothings[ri], expectedX, expectedY, actualX, actualY));
            }

            // MousePacer raw bypass at smoothing = 0
            var pRaw = new MousePacer(0);
            pRaw.Enqueue(42, -19);
            int rawEx, rawEy;
            pRaw.Step(3.0, out rawEx, out rawEy);
            Assert(rawEx == 42 && rawEy == -19 && !pRaw.HasPending, "MousePacer raw bypass failed");

            // MousePacer Reset behavior
            var pReset = new MousePacer(55);
            pReset.Enqueue(40, -25);
            int rx1, ry1;
            pReset.Step(3.0, out rx1, out ry1);
            Assert(pReset.HasPending, "Expected pending motion before Reset()");
            pReset.Reset();
            Assert(!pReset.HasPending && pReset.PendingX == 0.0 && pReset.PendingY == 0.0 &&
                   pReset.FracX == 0.0 && pReset.FracY == 0.0, "Reset() must clear all pending and fractional state");
            int rx2, ry2;
            pReset.Step(3.0, out rx2, out ry2);
            Assert(rx2 == 0 && ry2 == 0, "Step after Reset() must emit (0,0)");
            pReset.Enqueue(10, 5);
            int postSumX = 0, postSumY = 0, postGuard = 0;
            while (pReset.HasPending && postGuard < 500)
            {
                int ex, ey;
                pReset.Step(3.0, out ex, out ey);
                postSumX += ex;
                postSumY += ey;
                postGuard++;
            }
            Assert(postSumX == 10 && postSumY == 5, "Post-reset move must emit exact delta without leftover carry");

            // InputInjector 0x07 config packet clamping + raw bypass + pacer thread round-trip (via TestMoveSink, no SendInput)
            var recordedMoves = new List<int[]>();
            var recordedLock = new object();
            try
            {
                InputInjector.TestMoveSink = (dx, dy) =>
                {
                    lock (recordedLock)
                    {
                        recordedMoves.Add(new[] { dx, dy });
                    }
                };

                Assert(InputInjector.SmoothingPct == 55, "Initial InputInjector.SmoothingPct must be 55");
                InputInjector.ExecutePacket(new byte[] { 0x07, 255 });
                Assert(InputInjector.SmoothingPct == 100, "0x07 packet 255 must clamp to 100");
                InputInjector.ExecutePacket(new byte[] { 0x07, 80 });
                Assert(InputInjector.SmoothingPct == 80, "0x07 packet 80 failed");
                InputInjector.ExecutePacket(new byte[] { 0x07, 0 });
                Assert(InputInjector.SmoothingPct == 0, "0x07 packet 0 failed");

                byte[] movePkt = new byte[5];
                movePkt[0] = 0x01;
                Buffer.BlockCopy(BitConverter.GetBytes((short)17), 0, movePkt, 1, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((short)-9), 0, movePkt, 3, 2);
                InputInjector.ExecutePacket(movePkt);
                lock (recordedLock)
                {
                    Assert(recordedMoves.Count == 1 && recordedMoves[0][0] == 17 && recordedMoves[0][1] == -9,
                        "Raw bypass at smoothing=0 must emit synchronously without pacer delay");
                }

                // Zero delta must be ignored
                InputInjector.ExecutePacket(new byte[] { 0x01, 0, 0, 0, 0 });
                lock (recordedLock)
                {
                    Assert(recordedMoves.Count == 1, "Zero-delta mouse move must not emit");
                    recordedMoves.Clear();
                }

                // Paced thread round-trip at smoothing=55
                InputInjector.ExecutePacket(new byte[] { 0x07, 55 });
                Assert(InputInjector.SmoothingPct == 55, "0x07 packet 55 failed");
                byte[] burstPkt = new byte[5];
                burstPkt[0] = 0x01;
                Buffer.BlockCopy(BitConverter.GetBytes((short)120), 0, burstPkt, 1, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((short)-80), 0, burstPkt, 3, 2);
                InputInjector.ExecutePacket(burstPkt);

                int waitMs = 0;
                int pSumX = 0;
                int pSumY = 0;
                int pSteps = 0;
                while (waitMs < 1500)
                {
                    bool pending = InputInjector.HasPendingMotion;
                    lock (recordedLock)
                    {
                        pSumX = 0;
                        pSumY = 0;
                        pSteps = recordedMoves.Count;
                        foreach (int[] step in recordedMoves)
                        {
                            pSumX += step[0];
                            pSumY += step[1];
                        }
                    }
                    if (!pending && pSumX == 120 && pSumY == -80) break;
                    Thread.Sleep(5);
                    waitMs += 5;
                }
                Assert(!InputInjector.HasPendingMotion, "Pointer pacer thread did not drain within 1500ms");

                lock (recordedLock)
                {
                    pSteps = recordedMoves.Count;
                    pSumX = 0;
                    pSumY = 0;
                    foreach (int[] step in recordedMoves)
                    {
                        Assert(step[0] >= 0 && step[0] < 120, "Paced X step must be strictly smoothed");
                        Assert(step[1] <= 0 && step[1] > -80, "Paced Y step must be strictly smoothed");
                        pSumX += step[0];
                        pSumY += step[1];
                    }
                }
                Assert(pSteps >= 2, "Paced burst must emit multiple micro-steps, got " + pSteps);
                Assert(pSumX == 120 && pSumY == -80,
                    string.Format("Pacer thread total mismatch: expected (120,-80), got ({0},{1})", pSumX, pSumY));

                // ReleaseAllHeldInputs must clear pending pacer motion immediately
                byte[] clearPkt = new byte[5];
                clearPkt[0] = 0x01;
                Buffer.BlockCopy(BitConverter.GetBytes((short)400), 0, clearPkt, 1, 2);
                InputInjector.ExecutePacket(clearPkt);
                InputInjector.ReleaseAllHeldInputs();
                Assert(!InputInjector.HasPendingMotion, "ReleaseAllHeldInputs must clear pending pacer motion");
            }
            finally
            {
                InputInjector.Shutdown();
                InputInjector.TestMoveSink = null;
                InputInjector.SetSmoothingPct(MousePacer.DefaultSmoothingPct);
                InputInjector.ReleaseAllHeldInputs();
            }
        }

        private static void VerifyGamepadPackets()
        {
            bool? lastEnable = null;
            ushort gotButtons = 0;
            byte gotLt = 0, gotRt = 0;
            short gotLx = 0, gotLy = 0, gotRx = 0, gotRy = 0;
            int reportCount = 0;

            try
            {
                ViGEmGamepad.TestEnableSink = en => { lastEnable = en; };
                ViGEmGamepad.TestReportSink = (btn, lt, rt, lx, ly, rx, ry) =>
                {
                    gotButtons = btn;
                    gotLt = lt;
                    gotRt = rt;
                    gotLx = lx;
                    gotLy = ly;
                    gotRx = rx;
                    gotRy = ry;
                    reportCount++;
                };

                InputInjector.ExecutePacket(new byte[] { 0x09, 0x01 });
                Assert(lastEnable == true, "0x09 enable packet failed");
                InputInjector.ExecutePacket(new byte[] { 0x09, 0x00 });
                Assert(lastEnable == false, "0x09 disable packet failed");

                byte[] gpPkt = new byte[13];
                gpPkt[0] = 0x08;
                Buffer.BlockCopy(BitConverter.GetBytes((ushort)0x1401), 0, gpPkt, 1, 2); // A + LB + DPadUp
                gpPkt[3] = 200; // LT
                gpPkt[4] = 255; // RT
                Buffer.BlockCopy(BitConverter.GetBytes((short)-16384), 0, gpPkt, 5, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((short)32767), 0, gpPkt, 7, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((short)12345), 0, gpPkt, 9, 2);
                Buffer.BlockCopy(BitConverter.GetBytes((short)-32768), 0, gpPkt, 11, 2);
                InputInjector.ExecutePacket(gpPkt);

                Assert(reportCount == 1, "0x08 gamepad report must emit once");
                Assert(gotButtons == 0x1401 && gotLt == 200 && gotRt == 255, "0x08 buttons/triggers mismatch");
                Assert(gotLx == -16384 && gotLy == 32767 && gotRx == 12345 && gotRy == -32768, "0x08 thumbsticks mismatch");
            }
            finally
            {
                ViGEmGamepad.TestEnableSink = null;
                ViGEmGamepad.TestReportSink = null;
            }
        }

        private static void VerifyKeyCombinations()
        {
            var events = new List<string>();
            try
            {
                InputInjector.TestKeySink = (vk, up, flags) =>
                {
                    events.Add(string.Format("0x{0:X2}:{1}:{2:X}", vk, up ? "UP" : "DN", flags));
                };

                // Ctrl + C (mods = 1)
                InputInjector.SendKey(0x43, 2, 1);
                Assert(events.SequenceEqual(new[] { "0x11:DN:0", "0x43:DN:0", "0x43:UP:2", "0x11:UP:2" }),
                    "Ctrl+C sequence mismatch: " + string.Join(",", events));

                // Alt + Tab (mods = 2)
                events.Clear();
                InputInjector.SendKey(0x09, 2, 2);
                Assert(events.SequenceEqual(new[] { "0x12:DN:0", "0x09:DN:0", "0x09:UP:2", "0x12:UP:2" }),
                    "Alt+Tab sequence mismatch: " + string.Join(",", events));

                // Ctrl + Shift + Esc (mods = 1 | 4 = 5)
                events.Clear();
                InputInjector.SendKey(0x1B, 2, 5);
                Assert(events.SequenceEqual(new[] { "0x11:DN:0", "0x10:DN:0", "0x1B:DN:0", "0x1B:UP:2", "0x10:UP:2", "0x11:UP:2" }),
                    "Ctrl+Shift+Esc sequence mismatch: " + string.Join(",", events));

                // Ctrl + Alt + Del (mods = 1 | 2 = 3, Del has EXTENDEDKEY flag=1/3)
                events.Clear();
                InputInjector.SendKey(0x2E, 2, 3);
                Assert(events.SequenceEqual(new[] { "0x11:DN:0", "0x12:DN:0", "0x2E:DN:1", "0x2E:UP:3", "0x12:UP:2", "0x11:UP:2" }),
                    "Ctrl+Alt+Del sequence mismatch: " + string.Join(",", events));

                // Win + Shift + S special shortcut (code 13 -> mods = 4 | 8)
                events.Clear();
                InputInjector.ExecuteSpecialAction(13);
                Assert(events.SequenceEqual(new[] { "0x10:DN:0", "0x5B:DN:1", "0x53:DN:0", "0x53:UP:2", "0x5B:UP:3", "0x10:UP:2" }),
                    "Win+Shift+S sequence mismatch: " + string.Join(",", events));

                // Held modifiers via action=1 / ReleaseAllHeldInputs cleanup
                events.Clear();
                InputInjector.SendKey(0x11, 1, 0);
                InputInjector.SendKey(0x10, 1, 0);
                InputInjector.ReleaseAllHeldInputs();
                Assert(events.Contains("0x11:DN:0") && events.Contains("0x10:DN:0") &&
                       events.Contains("0x11:UP:2") && events.Contains("0x10:UP:2"),
                    "Held modifier ReleaseAllHeldInputs cleanup failed: " + string.Join(",", events));
            }
            finally
            {
                InputInjector.TestKeySink = null;
                InputInjector.ReleaseAllHeldInputs();
            }
        }

        private static void VerifyQr(string text)
        {
            bool[,] grid = QrCode.Encode(text);
            int size = grid.GetLength(0);
            Assert(size == grid.GetLength(1) && size >= 21 && (size - 17) % 4 == 0, "Invalid QR matrix dimensions");
            Assert(grid[size - 8, 8], "Dark module missing");
            Assert(grid[0, 0] && !grid[1, 1] && grid[3, 3] && grid[0, 6] && grid[6, 0], "Finder pattern invalid");

            int fmt1 = 0;
            for (int i = 0; i <= 5; i++) fmt1 = (fmt1 << 1) | (grid[8, i] ? 1 : 0);
            fmt1 = (fmt1 << 1) | (grid[8, 7] ? 1 : 0);
            fmt1 = (fmt1 << 1) | (grid[8, 8] ? 1 : 0);
            fmt1 = (fmt1 << 1) | (grid[7, 8] ? 1 : 0);
            for (int i = 5; i >= 0; i--) fmt1 = (fmt1 << 1) | (grid[i, 8] ? 1 : 0);

            int fmt2 = 0;
            for (int i = 0; i < 7; i++) fmt2 = (fmt2 << 1) | (grid[size - 1 - i, 8] ? 1 : 0);
            for (int i = 7; i < 15; i++) fmt2 = (fmt2 << 1) | (grid[8, size - 15 + i] ? 1 : 0);

            int[] validEcMFormats = new[] { 0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0 };
            Assert(fmt1 == fmt2, "QR format info copies do not match");
            Assert(validEcMFormats.Contains(fmt1), "QR format info is not a valid EC=M BCH code: 0x" + fmt1.ToString("X4"));
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static void VerifyEmbeddedWebAndLocalServer(string certDir, SecurityManager sec)
        {
            var assets = LocalWebServer.LoadEmbeddedWebAssets();
            string[] expectedAssets = new[]
            {
                "web/index.html",
                "web/setup.html",
                "web/manifest.webmanifest",
                "web/sw.js",
                "web/icon.svg",
                "web/icon-192.png",
                "web/icon-512.png",
                "web/css/app.css",
                "web/js/app.js",
                "web/js/trackpad.js",
                "web/js/keyboard.js",
                "web/js/transport-ws.js",
                "web/js/transport-ble.js"
            };
            foreach (string key in expectedAssets)
            {
                byte[] bytes;
                Assert(assets.TryGetValue(key, out bytes) && bytes != null && bytes.Length > 0,
                    "Missing or empty embedded asset: " + key);
            }

            string pin = sec.RotatePin();
            string caCrtPath = Path.Combine(certDir, "mobkey-ca.crt");
            byte[] caBytes = File.ReadAllBytes(caCrtPath);
            var captured = new List<byte[]>();
            var capLock = new object();

            using (var caCert = new X509Certificate2(caCrtPath))
            using (var srv = new LocalWebServer(
                0,
                0,
                caCrtPath,
                CertManager.LoadServerCertificate(certDir),
                sec,
                pkt =>
                {
                    lock (capLock) { captured.Add(pkt); }
                }))
            {
                srv.ServerError += msg => Console.Error.WriteLine("SERVER_ERR: " + msg);
                srv.Start();
                Assert(srv.IsRunning && srv.BoundHttpsPort > 0 && srv.BoundHttpPort > 0,
                    "LocalWebServer failed to bind ephemeral loopback ports");

                // HTTP setup server checks
                string respSetup = SendPlainHttpRequest(srv.BoundHttpPort, "GET /setup HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Assert(respSetup.StartsWith("HTTP/1.1 200 OK"), "HTTP /setup failed: " + respSetup.Split('\n')[0]);

                byte[] respCa = SendPlainHttpBytes(srv.BoundHttpPort, "GET /ca.crt HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Assert(respCa.Length == caBytes.Length && respCa.SequenceEqual(caBytes), "HTTP /ca.crt body mismatch");

                string respInfo = SendPlainHttpRequest(srv.BoundHttpPort, "GET /api/info HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Assert(respInfo.StartsWith("HTTP/1.1 200 OK") && respInfo.Contains("\"httpsPort\":"), "HTTP /api/info failed");

                string respForbidden = SendPlainHttpRequest(srv.BoundHttpPort, "GET /index.html HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Assert(respForbidden.StartsWith("HTTP/1.1 404 "), "HTTP /index.html must return 404");

                string respMethod = SendPlainHttpRequest(srv.BoundHttpPort, "POST /setup HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                Assert(respMethod.StartsWith("HTTP/1.1 405 "), "HTTP POST /setup must return 405");

                string respWsHttp = SendPlainHttpRequest(srv.BoundHttpPort,
                    "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");
                Assert(respWsHttp.StartsWith("HTTP/1.1 403 "), "HTTP WS upgrade must return 403");

                // HTTPS static + TLS CA trust + WSS protocol check
                using (var tcp = new TcpClient("127.0.0.1", srv.BoundHttpsPort))
                using (var ssl = new SslStream(tcp.GetStream(), false, (sender, cert, chain, errs) =>
                {
                    using (var c2 = new X509Certificate2(cert))
                    using (var customChain = new X509Chain())
                    {
                        customChain.ChainPolicy.ExtraStore.Add(caCert);
                        customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        if (!customChain.Build(c2)) return false;
                        return customChain.ChainElements[customChain.ChainElements.Count - 1].Certificate.Thumbprint == caCert.Thumbprint;
                    }
                }))
                {
                    ssl.AuthenticateAsClient("127.0.0.1", null, SslProtocols.Tls12, false);

                    WriteAscii(ssl, "GET /manifest.webmanifest HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: keep-alive\r\n\r\n");
                    string manResp = ReadHttpResponseText(ssl);
                    Assert(manResp.StartsWith("HTTP/1.1 200 OK") && manResp.Contains("application/manifest+json"),
                        "HTTPS /manifest.webmanifest failed");

                    WriteAscii(ssl, "GET /api/info HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: keep-alive\r\n\r\n");
                    string httpsInfo = ReadHttpResponseText(ssl);
                    Assert(httpsInfo.StartsWith("HTTP/1.1 200 OK") && httpsInfo.Contains("\"interfaces\":"),
                        "HTTPS /api/info failed");

                    WriteAscii(ssl, "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
                    string wsHdr = ReadHeaderOnly(ssl);
                    Assert(wsHdr.StartsWith("HTTP/1.1 101 "), "WSS upgrade failed: " + wsHdr);

                    byte[] fNeedPin = ReadWsFrame(ssl);
                    Assert(fNeedPin.Length >= 2 && fNeedPin[0] == 0x80 && fNeedPin[1] == 0x00, "Expected NeedPin on connect");

                    // Unauthenticated 0x01 and 0x13 must NOT dispatch or mint tokens
                    WriteWsMaskedBinary(ssl, new byte[] { 0x01, 5, 0, 5, 0 });
                    byte[] fRej = ReadWsFrame(ssl);
                    Assert(fRej.Length >= 2 && fRej[0] == 0x80 && fRej[1] == 0x00, "Expected NeedPin rejection");
                    WriteWsMaskedBinary(ssl, new byte[] { 0x13, (byte)'X' });
                    byte[] fRejTrust = ReadWsFrame(ssl);
                    Assert(fRejTrust.Length >= 2 && fRejTrust[0] == 0x80 && fRejTrust[1] == 0x00, "Unauthenticated 0x13 must be rejected");
                    Assert(sec.GetTrustedDevices().Count == 0, "Unauthenticated 0x13 must not mint trust device");
                    lock (capLock) { Assert(captured.Count == 0, "Unauthenticated packet leaked to dispatcher"); }

                    // Bad PIN
                    WriteWsMaskedBinary(ssl, BuildAuthPacket("000000", "SelfTest"));
                    byte[] fBad = ReadWsFrame(ssl);
                    Assert(fBad.Length >= 2 && fBad[0] == 0x80 && fBad[1] == 0x02, "Expected BadPin");

                    // Valid PIN
                    WriteWsMaskedBinary(ssl, BuildAuthPacket(pin, "SelfTest"));
                    byte[] fOk = ReadWsFrame(ssl);
                    Assert(fOk.Length >= 2 && fOk[0] == 0x80 && fOk[1] == 0x01, "Expected Auth OK");

                    // Authenticated 0x01 + 0x07 + 0x11 Ping
                    WriteWsMaskedBinary(ssl, new byte[] { 0x01, 7, 0, 250, 255 });
                    WriteWsMaskedBinary(ssl, new byte[] { 0x07, 55 });
                    WriteWsMaskedBinary(ssl, new byte[] { 0x11, 99, 0, 0, 0 });
                    byte[] fPong = ReadWsFrame(ssl);
                    Assert(fPong.Length == 5 && fPong[0] == 0x81 && fPong[1] == 99, "Expected Pong 99");

                    lock (capLock)
                    {
                        Assert(captured.Count == 2 && captured[0][0] == 0x01 && captured[1][0] == 0x07 && captured[1][1] == 55,
                            "Authenticated 0x01/0x07 packets not dispatched cleanly");
                    }

                    srv.KickAllClients();
                    byte[] fKick = ReadWsFrame(ssl);
                    Assert(fKick.Length >= 2 && fKick[0] == 0x82 && fKick[1] == 0x01, "Expected Kick notice [0x82, 0x01]");
                }

                // Trusted device flow: PIN -> 0x13 -> 0x83 token -> reconnect with 0x12 (no PIN) -> kick -> revoke -> rejected
                byte[] issuedToken = null;
                byte[] expectedServerId = null;
                string freshPin = sec.RotatePin();
                SslStream ssl1;
                using (var tcp1 = OpenTrustedTlsWs(srv.BoundHttpsPort, caCert, out ssl1))
                using (ssl1)
                {
                    byte[] hello1 = ReadWsFrame(ssl1);
                    Assert(hello1.Length == 11 && hello1[0] == 0x80 && hello1[1] == 0x00, "Expected 11-byte NeedPin+ServerId");
                    expectedServerId = hello1.Skip(3).Take(8).ToArray();

                    WriteWsMaskedBinary(ssl1, BuildAuthPacket(freshPin, "TrustedPhone"));
                    byte[] ok1 = ReadWsFrame(ssl1);
                    Assert(ok1.Length == 11 && ok1[0] == 0x80 && ok1[1] == 0x01 && ok1[2] == 0x00, "Expected PIN Auth OK");

                    byte[] reqTrust = Encoding.UTF8.GetBytes("TrustedPhone");
                    byte[] pkt13 = new byte[1 + reqTrust.Length];
                    pkt13[0] = 0x13;
                    Buffer.BlockCopy(reqTrust, 0, pkt13, 1, reqTrust.Length);
                    WriteWsMaskedBinary(ssl1, pkt13);

                    byte[] tokResp = ReadWsFrame(ssl1);
                    Assert(tokResp.Length == 17 && tokResp[0] == 0x83, "Expected [0x83, ...16-byte token]");
                    issuedToken = tokResp.Skip(1).Take(16).ToArray();

                    // Duplicate 0x13 in the same PIN session must not mint a second trusted entry
                    WriteWsMaskedBinary(ssl1, pkt13);
                    WriteWsMaskedBinary(ssl1, new byte[] { 0x11, 77, 0, 0, 0 });
                    byte[] pongDup = ReadWsFrame(ssl1);
                    Assert(pongDup.Length == 5 && pongDup[0] == 0x81 && pongDup[1] == 77,
                        "Duplicate 0x13 must be ignored without extra 0x83 frame");
                }

                var trustedList = sec.GetTrustedDevices();
                Assert(trustedList.Count == 1 && trustedList[0].Name == "TrustedPhone", "Trusted device must be recorded");
                string trustedId = trustedList[0].Id;

                // Rotate PIN to verify trusted token works independently of session PIN
                sec.RotatePin();
                lock (capLock) { captured.Clear(); }

                SslStream ssl2;
                using (var tcp2 = OpenTrustedTlsWs(srv.BoundHttpsPort, caCert, out ssl2))
                using (ssl2)
                {
                    byte[] hello2 = ReadWsFrame(ssl2);
                    Assert(hello2.Length == 11 && hello2[0] == 0x80 && hello2[1] == 0x00 &&
                           hello2.Skip(3).Take(8).SequenceEqual(expectedServerId),
                        "Second connection must expose identical ServerId");

                    byte[] nameBytes = Encoding.UTF8.GetBytes("TrustedPhoneRenamed");
                    byte[] pkt12 = new byte[1 + 16 + nameBytes.Length];
                    pkt12[0] = 0x12;
                    Buffer.BlockCopy(issuedToken, 0, pkt12, 1, 16);
                    Buffer.BlockCopy(nameBytes, 0, pkt12, 17, nameBytes.Length);
                    WriteWsMaskedBinary(ssl2, pkt12);

                    byte[] ok2 = ReadWsFrame(ssl2);
                    Assert(ok2.Length == 11 && ok2[0] == 0x80 && ok2[1] == 0x01 && ok2[2] == 0x01,
                        "Expected Token Auth OK (status=1, detail=1) without PIN");

                    WriteWsMaskedBinary(ssl2, new byte[] { 0x01, 3, 0, 4, 0 });
                    WriteWsMaskedBinary(ssl2, new byte[] { 0x11, 42, 0, 0, 0 });
                    byte[] pong2 = ReadWsFrame(ssl2);
                    Assert(pong2.Length == 5 && pong2[0] == 0x81 && pong2[1] == 42, "Expected Pong 42 after token auth");
                    lock (capLock)
                    {
                        Assert(captured.Count == 1 && captured[0][0] == 0x01, "Token-authenticated 0x01 must dispatch");
                    }

                    srv.KickTrustedDevice(trustedId);
                    byte[] kickNotice = ReadWsFrame(ssl2);
                    Assert(kickNotice.Length >= 2 && kickNotice[0] == 0x82 && kickNotice[1] == 0x01,
                        "KickTrustedDevice must send [0x82, 0x01]");
                }

                // Revoke and verify old token is rejected and input blocked
                Assert(sec.RevokeTrustedDevice(trustedId), "RevokeTrustedDevice must succeed");
                lock (capLock) { captured.Clear(); }
                SslStream ssl3;
                using (var tcp3 = OpenTrustedTlsWs(srv.BoundHttpsPort, caCert, out ssl3))
                using (ssl3)
                {
                    ReadWsFrame(ssl3); // NeedPin
                    byte[] pkt12Old = new byte[1 + 16];
                    pkt12Old[0] = 0x12;
                    Buffer.BlockCopy(issuedToken, 0, pkt12Old, 1, 16);
                    WriteWsMaskedBinary(ssl3, pkt12Old);

                    byte[] rej = ReadWsFrame(ssl3);
                    Assert(rej.Length == 11 && rej[0] == 0x80 && rej[1] == 0x00 && rej[2] == 0x01,
                        "Revoked token must be rejected with NeedPin detail=1");

                    WriteWsMaskedBinary(ssl3, new byte[] { 0x01, 9, 0, 9, 0 });
                    byte[] rejInput = ReadWsFrame(ssl3);
                    Assert(rejInput.Length >= 2 && rejInput[0] == 0x80 && rejInput[1] == 0x00,
                        "Input after revoked token must be rejected");
                    lock (capLock) { Assert(captured.Count == 0, "Input after revoked token must not dispatch"); }
                }
            }
        }

        private static TcpClient OpenTrustedTlsWs(int httpsPort, X509Certificate2 caCert, out SslStream sslOut)
        {
            var tcp = new TcpClient("127.0.0.1", httpsPort);
            var ssl = new SslStream(tcp.GetStream(), false, (sender, cert, chain, errs) =>
            {
                using (var c2 = new X509Certificate2(cert))
                using (var customChain = new X509Chain())
                {
                    customChain.ChainPolicy.ExtraStore.Add(caCert);
                    customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                    customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    if (!customChain.Build(c2)) return false;
                    return customChain.ChainElements[customChain.ChainElements.Count - 1].Certificate.Thumbprint == caCert.Thumbprint;
                }
            });
            ssl.AuthenticateAsClient("127.0.0.1", null, SslProtocols.Tls12, false);
            WriteAscii(ssl, "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n");
            string hdr = ReadHeaderOnly(ssl);
            Assert(hdr.StartsWith("HTTP/1.1 101 "), "Trusted WS upgrade failed: " + hdr);
            sslOut = ssl;
            return tcp;
        }

        private static byte[] BuildAuthPacket(string pin, string name)
        {
            byte[] text = Encoding.UTF8.GetBytes(pin + "|" + name);
            byte[] pkt = new byte[1 + text.Length];
            pkt[0] = 0x10;
            Buffer.BlockCopy(text, 0, pkt, 1, text.Length);
            return pkt;
        }

        private static void WriteAscii(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        private static string SendPlainHttpRequest(int port, string req)
        {
            using (var tcp = new TcpClient("127.0.0.1", port))
            using (var ns = tcp.GetStream())
            {
                WriteAscii(ns, req);
                return ReadHttpResponseText(ns);
            }
        }

        private static byte[] SendPlainHttpBytes(int port, string req)
        {
            using (var tcp = new TcpClient("127.0.0.1", port))
            using (var ns = tcp.GetStream())
            {
                WriteAscii(ns, req);
                string hdr = ReadHeaderOnly(ns);
                int len = ParseContentLength(hdr);
                byte[] body = new byte[len];
                int off = 0;
                while (off < len)
                {
                    int n = ns.Read(body, off, len - off);
                    if (n <= 0) break;
                    off += n;
                }
                return body;
            }
        }

        private static string ReadHttpResponseText(Stream s)
        {
            string hdr = ReadHeaderOnly(s);
            int len = ParseContentLength(hdr);
            if (len <= 0) return hdr;
            byte[] body = new byte[len];
            int off = 0;
            while (off < len)
            {
                int n = s.Read(body, off, len - off);
                if (n <= 0) break;
                off += n;
            }
            return hdr + Encoding.UTF8.GetString(body, 0, off);
        }

        private static string ReadHeaderOnly(Stream s)
        {
            var ms = new MemoryStream();
            int state = 0;
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) break;
                ms.WriteByte((byte)b);
                if (state == 0 && b == '\r') state = 1;
                else if (state == 1 && b == '\n') state = 2;
                else if (state == 2 && b == '\r') state = 3;
                else if (state == 3 && b == '\n') break;
                else state = (b == '\r') ? 1 : 0;
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        private static int ParseContentLength(string hdr)
        {
            foreach (string line in hdr.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int val;
                    if (int.TryParse(line.Substring(15).Trim(), out val)) return val;
                }
            }
            return 0;
        }

        private static void WriteWsMaskedBinary(Stream s, byte[] payload)
        {
            byte[] mask = new byte[] { 0x12, 0x34, 0x56, 0x78 };
            int len = payload.Length;
            byte[] frame = new byte[2 + 4 + len];
            frame[0] = 0x82;
            frame[1] = (byte)(0x80 | len);
            Buffer.BlockCopy(mask, 0, frame, 2, 4);
            for (int i = 0; i < len; i++) frame[6 + i] = (byte)(payload[i] ^ mask[i & 3]);
            s.Write(frame, 0, frame.Length);
            s.Flush();
        }

        private static byte[] ReadWsFrame(Stream s)
        {
            int b0 = s.ReadByte();
            int b1 = s.ReadByte();
            if (b0 < 0 || b1 < 0) return new byte[0];
            int len = b1 & 0x7F;
            if (len == 126)
            {
                len = (s.ReadByte() << 8) | s.ReadByte();
            }
            byte[] buf = new byte[len];
            int off = 0;
            while (off < len)
            {
                int n = s.Read(buf, off, len - off);
                if (n <= 0) break;
                off += n;
            }
            return buf;
        }

        private static string FindLegacyRoot()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (Directory.Exists(Path.Combine(exeDir, "certs"))) return exeDir;
            string parent = Path.GetFullPath(Path.Combine(exeDir, ".."));
            if (Directory.Exists(Path.Combine(parent, "certs"))) return parent;
            return Environment.CurrentDirectory;
        }
    }
}
