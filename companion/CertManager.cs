using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MobKeyCompanion
{
    public sealed class NetworkEndpointInfo
    {
        public string InterfaceName { get; set; }
        public string IpAddress { get; set; }
        public bool IsBluetoothPan { get; set; }
        public bool IsWifi { get; set; }

        public string DisplayLabel
        {
            get
            {
                string tag = IsBluetoothPan ? "Bluetooth PAN" : (IsWifi ? "Wi-Fi" : "LAN");
                return string.Format("{0} ({1} - {2})", IpAddress, tag, InterfaceName);
            }
        }
    }

    public static class CertManager
    {
        public const string ServerPfxPassword = "mobkey-local-cert-pass";

        public static List<NetworkEndpointInfo> GetLocalEndpoints()
        {
            var list = new List<NetworkEndpointInfo>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string nameLower = (ni.Name ?? "").ToLowerInvariant();
                    string descLower = (ni.Description ?? "").ToLowerInvariant();
                    if (descLower.Contains("virtual") || descLower.Contains("vmware") ||
                        descLower.Contains("vbox") || descLower.Contains("hyper-v") ||
                        descLower.Contains("wsl") || descLower.Contains("loopback"))
                    {
                        continue;
                    }

                    bool isBt = nameLower.Contains("bluetooth") || descLower.Contains("bluetooth") ||
                                descLower.Contains("personal area network");
                    bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                                  nameLower.Contains("wi-fi") || nameLower.Contains("wifi");

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;

                        list.Add(new NetworkEndpointInfo
                        {
                            InterfaceName = ni.Name,
                            IpAddress = ip,
                            IsBluetoothPan = isBt,
                            IsWifi = isWifi
                        });
                    }
                }
            }
            catch
            {
            }

            // Sort: Wi-Fi first, Bluetooth PAN second, others after
            return list
                .OrderBy(e => e.IsWifi ? 0 : (e.IsBluetoothPan ? 1 : 2))
                .ThenBy(e => e.IpAddress, StringComparer.Ordinal)
                .ToList();
        }

        public static string ResolvePortableCertDir(string legacyRootDir)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string targetDir = Path.Combine(localAppData, "MobKey", "certs");
            Directory.CreateDirectory(targetDir);

            string targetCaPfx = Path.Combine(targetDir, "mobkey-ca.pfx");
            if (!File.Exists(targetCaPfx) && !string.IsNullOrEmpty(legacyRootDir))
            {
                string legacyCertDir = Path.Combine(legacyRootDir, "certs");
                string legacyCaPfx = Path.Combine(legacyCertDir, "mobkey-ca.pfx");
                if (File.Exists(legacyCaPfx))
                {
                    foreach (string name in new[] { "mobkey-ca.pfx", "mobkey-ca.crt", "server.pfx", "san-state.txt" })
                    {
                        string src = Path.Combine(legacyCertDir, name);
                        string dst = Path.Combine(targetDir, name);
                        if (File.Exists(src) && !File.Exists(dst))
                        {
                            try { File.Copy(src, dst, false); } catch { }
                        }
                    }
                }
            }
            return targetDir;
        }

        public static X509Certificate2 LoadServerCertificate(string certDir)
        {
            string serverPfxPath = Path.Combine(certDir, "server.pfx");
            return new X509Certificate2(
                serverPfxPath,
                ServerPfxPassword,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        }

        public static string BuildNetworkInfoJson(int httpsPort, int httpPort)
        {
            var eps = GetLocalEndpoints();
            var sb = new StringBuilder();
            sb.Append("{\"hostname\":\"").Append(EscapeJson(Environment.MachineName)).Append('"');
            sb.Append(",\"httpsPort\":").Append(httpsPort);
            sb.Append(",\"httpPort\":").Append(httpPort);
            sb.Append(",\"ips\":[");
            for (int i = 0; i < eps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(EscapeJson(eps[i].IpAddress)).Append('"');
            }
            sb.Append("],\"interfaces\":[");
            for (int i = 0; i < eps.Count; i++)
            {
                if (i > 0) sb.Append(',');
                string kind = eps[i].IsBluetoothPan ? "bluetooth-pan" : (eps[i].IsWifi ? "wifi" : "lan");
                sb.Append("{\"name\":\"").Append(EscapeJson(eps[i].InterfaceName))
                  .Append("\",\"ip\":\"").Append(EscapeJson(eps[i].IpAddress))
                  .Append("\",\"kind\":\"").Append(kind).Append("\"}");
            }
            sb.Append("],\"vigemInstalled\":").Append(ViGEmGamepad.IsDriverInstalled() ? "true" : "false");
            sb.Append('}');
            return sb.ToString();
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "");
        }

        public static List<string> GetAllSanIps()
        {
            var ips = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ep in GetLocalEndpoints())
            {
                ips.Add(ep.IpAddress);
            }
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    string nameLower = (ni.Name ?? "").ToLowerInvariant();
                    string descLower = (ni.Description ?? "").ToLowerInvariant();
                    bool isBt = nameLower.Contains("bluetooth") || descLower.Contains("bluetooth") ||
                                descLower.Contains("personal area network");
                    if (!isBt) continue;

                    IPInterfaceProperties props = ni.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        ips.Add(ip);
                    }
                }
            }
            catch
            {
            }
            var sorted = ips.ToList();
            sorted.Sort(StringComparer.Ordinal);
            return sorted;
        }

        public static bool IsBluetoothPanConnected(out string panIp)
        {
            panIp = null;
            var bt = GetLocalEndpoints().FirstOrDefault(e => e.IsBluetoothPan);
            if (bt != null)
            {
                panIp = bt.IpAddress;
                return true;
            }
            return false;
        }

        public static bool CheckAppFirewallBlocked(string exePath, out string summary)
        {
            summary = "Firewall: Public profile allows MobKey.exe (or unchecked)";
            if (string.IsNullOrEmpty(exePath))
            {
                summary = "Firewall: Executable path unknown";
                return false;
            }

            try
            {
                string exeName = Path.GetFileName(exePath);
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh.exe",
                    Arguments = "advfirewall firewall show rule name=all dir=in verbose",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return false;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(4000);

                    string normTarget = exePath.Trim().ToLowerInvariant();
                    bool hasPublicBlock = false;
                    bool hasAllowPublic = false;

                    string curProg = "";
                    string curProfiles = "";
                    string curAction = "";
                    bool curEnabled = false;

                    Action flushRule = () =>
                    {
                        if (!curEnabled) return;
                        if (!string.IsNullOrEmpty(curProg) &&
                            (curProg.Equals(normTarget, StringComparison.OrdinalIgnoreCase) ||
                             curProg.IndexOf("\\" + exeName, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            bool pub = curProfiles.IndexOf("public", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                       curProfiles.IndexOf("any", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (pub && curAction.Equals("block", StringComparison.OrdinalIgnoreCase))
                                hasPublicBlock = true;
                            if (pub && curAction.Equals("allow", StringComparison.OrdinalIgnoreCase))
                                hasAllowPublic = true;
                        }
                    };

                    foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = rawLine.Trim();
                        if (line.StartsWith("Rule Name:", StringComparison.OrdinalIgnoreCase))
                        {
                            flushRule();
                            curProg = "";
                            curProfiles = "";
                            curAction = "";
                            curEnabled = false;
                        }
                        else if (line.StartsWith("Enabled:", StringComparison.OrdinalIgnoreCase))
                        {
                            curEnabled = line.Substring(8).Trim().Equals("Yes", StringComparison.OrdinalIgnoreCase);
                        }
                        else if (line.StartsWith("Profiles:", StringComparison.OrdinalIgnoreCase))
                        {
                            curProfiles = line.Substring(9).Trim();
                        }
                        else if (line.StartsWith("Program:", StringComparison.OrdinalIgnoreCase))
                        {
                            curProg = line.Substring(8).Trim();
                        }
                        else if (line.StartsWith("Action:", StringComparison.OrdinalIgnoreCase))
                        {
                            curAction = line.Substring(7).Trim();
                        }
                    }
                    flushRule();

                    if (hasPublicBlock)
                    {
                        summary = "Firewall BLOCKS " + exeName + " on Public networks (blocks BT PAN / Wi-Fi)";
                        return true;
                    }
                    summary = hasAllowPublic
                        ? "Firewall: " + exeName + " allowed on Public & Private networks"
                        : "Firewall: No Public block found for " + exeName;
                    return false;
                }
            }
            catch
            {
                summary = "Firewall: Unable to query rules";
                return false;
            }
        }

        public static bool RunFirewallFixUac(string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return false;
            string safeProg = exePath.Replace("\"", "");
            string exeName = Path.GetFileName(safeProg);
            string cmd = string.Format(
                "netsh advfirewall firewall delete rule name=\"{1}\" program=\"{0}\" dir=in >nul 2>&1 & " +
                "netsh advfirewall firewall delete rule name=\"MobKey Remote Controller\" dir=in >nul 2>&1 & " +
                "netsh advfirewall firewall add rule name=\"MobKey Remote Controller\" dir=in action=allow program=\"{0}\" profile=private,public enable=yes",
                safeProg, exeName);
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + cmd,
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) return false;
                p.WaitForExit(15000);
                return p.ExitCode == 0;
            }
        }

        public static bool EnsureCertificates(string certDir, out string fingerprint)
        {
            Directory.CreateDirectory(certDir);
            string caPfxPath = Path.Combine(certDir, "mobkey-ca.pfx");
            string caCrtPath = Path.Combine(certDir, "mobkey-ca.crt");
            string serverPfxPath = Path.Combine(certDir, "server.pfx");
            string sanStatePath = Path.Combine(certDir, "san-state.txt");

            X509Certificate2 caCert = LoadOrCreateRootCa(caPfxPath, caCrtPath);

            var ips = GetAllSanIps();
            string hostName = Environment.MachineName;
            string sanSignature = string.Join(",", ips) + "|" + hostName;

            bool needLeafRegen = !File.Exists(serverPfxPath) || !File.Exists(sanStatePath);
            if (!needLeafRegen)
            {
                string prevSig = File.ReadAllText(sanStatePath, Encoding.UTF8).Trim();
                if (!string.Equals(prevSig, sanSignature, StringComparison.Ordinal))
                {
                    needLeafRegen = true;
                }
                else
                {
                    try
                    {
                        using (var existing = new X509Certificate2(serverPfxPath, ServerPfxPassword, X509KeyStorageFlags.Exportable))
                        {
                            if (existing.NotAfter < DateTime.UtcNow.AddDays(30) ||
                                !string.Equals(existing.Issuer, caCert.Subject, StringComparison.Ordinal))
                            {
                                needLeafRegen = true;
                            }
                        }
                    }
                    catch
                    {
                        needLeafRegen = true;
                    }
                }
            }

            if (needLeafRegen)
            {
                CreateAndSaveServerCert(caCert, ips, hostName, serverPfxPath);
                File.WriteAllText(sanStatePath, sanSignature, Encoding.UTF8);
            }

            fingerprint = caCert.Thumbprint ?? "";
            caCert.Dispose();
            return needLeafRegen;
        }

        private static X509Certificate2 LoadOrCreateRootCa(string caPfxPath, string caCrtPath)
        {
            if (File.Exists(caPfxPath))
            {
                try
                {
                    var loaded = new X509Certificate2(caPfxPath, ServerPfxPassword, X509KeyStorageFlags.Exportable);
                    if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.UtcNow.AddDays(90))
                    {
                        if (!File.Exists(caCrtPath))
                        {
                            File.WriteAllBytes(caCrtPath, loaded.Export(X509ContentType.Cert));
                        }
                        return loaded;
                    }
                    loaded.Dispose();
                }
                catch
                {
                }
            }

            using (RSA rsa = RSA.Create(2048))
            {
                var dn = new X500DistinguishedName("CN=MobKey Local Root CA, O=MobKey, OU=Local Device Trust");
                var req = new CertificateRequest(dn, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

                DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
                using (X509Certificate2 created = req.CreateSelfSigned(now, now.AddYears(10)))
                {
                    byte[] pfxBytes = created.Export(X509ContentType.Pfx, ServerPfxPassword);
                    File.WriteAllBytes(caPfxPath, pfxBytes);
                    File.WriteAllBytes(caCrtPath, created.Export(X509ContentType.Cert));
                    return new X509Certificate2(pfxBytes, ServerPfxPassword, X509KeyStorageFlags.Exportable);
                }
            }
        }

        private static void CreateAndSaveServerCert(X509Certificate2 caCert, List<string> ips, string hostName, string serverPfxPath)
        {
            using (RSA leafRsa = RSA.Create(2048))
            {
                var dn = new X500DistinguishedName("CN=MobKey Server, O=MobKey");
                var req = new CertificateRequest(dn, leafRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                    new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

                // Authority Key Identifier matching CA Subject Key Identifier if present
                var caSki = caCert.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault();
                if (caSki != null && !string.IsNullOrEmpty(caSki.SubjectKeyIdentifier))
                {
                    byte[] skiBytes = HexToBytes(caSki.SubjectKeyIdentifier);
                    if (skiBytes.Length > 0 && skiBytes.Length < 120)
                    {
                        byte[] akiPayload = new byte[4 + skiBytes.Length];
                        akiPayload[0] = 0x30;
                        akiPayload[1] = (byte)(2 + skiBytes.Length);
                        akiPayload[2] = 0x80;
                        akiPayload[3] = (byte)skiBytes.Length;
                        Buffer.BlockCopy(skiBytes, 0, akiPayload, 4, skiBytes.Length);
                        req.CertificateExtensions.Add(new X509Extension(new Oid("2.5.29.35"), akiPayload, false));
                    }
                }

                var san = new SubjectAlternativeNameBuilder();
                san.AddIpAddress(IPAddress.Loopback);
                san.AddDnsName("localhost");
                if (!string.IsNullOrWhiteSpace(hostName))
                {
                    san.AddDnsName(hostName);
                    san.AddDnsName(hostName + ".local");
                }
                foreach (string ipStr in ips)
                {
                    IPAddress ip;
                    if (IPAddress.TryParse(ipStr, out ip))
                    {
                        san.AddIpAddress(ip);
                    }
                }
                req.CertificateExtensions.Add(san.Build());

                byte[] serial = new byte[16];
                using (var rng = new RNGCryptoServiceProvider())
                {
                    rng.GetBytes(serial);
                    serial[0] &= 0x7F;
                    if (serial[0] == 0) serial[0] = 1;
                }

                DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
                // Chrome requires leaf cert lifetime <= 398 days
                DateTimeOffset expires = now.AddDays(390);
                if (expires > caCert.NotAfter) expires = caCert.NotAfter;

                using (X509Certificate2 leafCertOnly = req.Create(caCert, now, expires, serial))
                using (X509Certificate2 leafWithKey = leafCertOnly.CopyWithPrivateKey(leafRsa))
                {
                    byte[] pfxBytes = leafWithKey.Export(X509ContentType.Pfx, ServerPfxPassword);
                    File.WriteAllBytes(serverPfxPath, pfxBytes);
                }
            }
        }

        private static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex)) return new byte[0];
            string clean = hex.Replace(" ", "").Replace(":", "");
            if (clean.Length % 2 != 0) return new byte[0];
            byte[] res = new byte[clean.Length / 2];
            for (int i = 0; i < res.Length; i++)
            {
                res[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
            }
            return res;
        }
    }
}
