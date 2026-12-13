using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace MobKeyCompanion
{
    public enum AuthStatus : byte
    {
        NeedPin = 0,
        Ok = 1,
        BadPin = 2,
        LockedOut = 3
    }

    public sealed class AuthResult
    {
        public AuthStatus Status { get; set; }
        public byte Detail { get; set; }
        public bool Success { get { return Status == AuthStatus.Ok; } }
    }

    public sealed class TrustedDeviceInfo
    {
        public string Id { get; set; }
        public string Name { get; set; }
        internal string TokenHash { get; set; }
        public string LastTransport { get; set; }
        public string LastAddress { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime LastUsedUtc { get; set; }

        public TrustedDeviceInfo Clone()
        {
            return new TrustedDeviceInfo
            {
                Id = Id,
                Name = Name,
                TokenHash = TokenHash,
                LastTransport = LastTransport,
                LastAddress = LastAddress,
                CreatedUtc = CreatedUtc,
                LastUsedUtc = LastUsedUtc
            };
        }

        public string FormatDisplayLine()
        {
            string tr = string.IsNullOrEmpty(LastTransport) ? "Trusted" : LastTransport;
            string when = FormatLocalTime(LastUsedUtc);
            return string.Format("{0}  [{1}]  -  {2}", Name, tr, when);
        }

        private static string FormatLocalTime(DateTime utc)
        {
            if (utc == DateTime.MinValue) return "unknown";
            DateTime local = utc.ToLocalTime();
            DateTime today = DateTime.Now.Date;
            if (local.Date == today) return "Today " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
            if (local.Date == today.AddDays(-1)) return "Yesterday " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
            return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
    }

    public sealed class SecurityManager
    {
        private readonly object _lock = new object();
        private readonly RNGCryptoServiceProvider _rng = new RNGCryptoServiceProvider();
        private readonly string _trustStorePath;
        private string _pin;
        private string _serverId;
        private byte[] _serverIdBytes;
        private readonly List<TrustedDeviceInfo> _trustedDevices = new List<TrustedDeviceInfo>();
        private readonly Dictionary<string, int> _failedAttempts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _lockoutUntil = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private const int MaxFailedAttempts = 5;
        private const int LockoutSeconds = 30;
        private const int MaxTrustedDevices = 64;
        public const int TrustTokenByteLength = 16;
        public const int ServerIdByteLength = 8;

        public event Action<string> PinChanged;
        public event Action TrustedDevicesChanged;

        public SecurityManager() : this(null)
        {
        }

        public SecurityManager(string trustStorePath)
        {
            _trustStorePath = string.IsNullOrWhiteSpace(trustStorePath) ? null : trustStorePath;
            _pin = GenerateSixDigitPin();
            LoadOrInitTrustStore();
        }

        public string CurrentPin
        {
            get
            {
                lock (_lock)
                {
                    return _pin;
                }
            }
        }

        public string ServerId
        {
            get
            {
                lock (_lock)
                {
                    return _serverId;
                }
            }
        }

        public byte[] BuildAuthStatusPacket(AuthStatus status, byte detail)
        {
            byte[] pkt = new byte[3 + ServerIdByteLength];
            pkt[0] = 0x80;
            pkt[1] = (byte)status;
            pkt[2] = detail;
            lock (_lock)
            {
                if (_serverIdBytes != null && _serverIdBytes.Length == ServerIdByteLength)
                {
                    Buffer.BlockCopy(_serverIdBytes, 0, pkt, 3, ServerIdByteLength);
                }
            }
            return pkt;
        }

        public static string SanitizeDeviceName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "Phone";
            string cleaned = rawName.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Replace('|', ' ').Trim();
            if (cleaned.Length > 64)
            {
                int cut = char.IsHighSurrogate(cleaned[63]) ? 63 : 64;
                cleaned = cleaned.Substring(0, cut).Trim();
            }
            return string.IsNullOrEmpty(cleaned) ? "Phone" : cleaned;
        }

        public string RotatePin()
        {
            string next = GenerateSixDigitPin();
            lock (_lock)
            {
                _pin = next;
                _failedAttempts.Clear();
                _lockoutUntil.Clear();
            }
            var handler = PinChanged;
            if (handler != null) handler(next);
            return next;
        }

        public AuthResult VerifyPin(string clientKey, string candidatePin)
        {
            if (string.IsNullOrEmpty(clientKey)) clientKey = "unknown";
            if (candidatePin == null) candidatePin = string.Empty;
            candidatePin = candidatePin.Trim();

            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                AuthResult lockedResult = CheckLockoutLocked(clientKey, now);
                if (lockedResult != null) return lockedResult;

                if (ConstantTimeEquals(_pin, candidatePin))
                {
                    _failedAttempts.Remove(clientKey);
                    _lockoutUntil.Remove(clientKey);
                    return new AuthResult { Status = AuthStatus.Ok, Detail = 0 };
                }

                return RecordFailureLocked(clientKey, now, AuthStatus.BadPin);
            }
        }

        public byte[] IssueTrustToken(string deviceName, string transport, string remoteAddress, out TrustedDeviceInfo issuedDevice)
        {
            byte[] rawToken = new byte[TrustTokenByteLength];
            byte[] idBytes = new byte[6];
            _rng.GetBytes(rawToken);
            _rng.GetBytes(idBytes);

            string tokenHash = ComputeSha256Hex(rawToken);
            string idHex = ToHexLower(idBytes);
            DateTime now = DateTime.UtcNow;
            string cleanName = SanitizeDeviceName(deviceName);
            string cleanTransport = string.IsNullOrWhiteSpace(transport) ? "Wi-Fi" : transport.Trim();
            string cleanAddr = string.IsNullOrWhiteSpace(remoteAddress) ? "" : remoteAddress.Trim();

            var entry = new TrustedDeviceInfo
            {
                Id = idHex,
                Name = cleanName,
                TokenHash = tokenHash,
                LastTransport = cleanTransport,
                LastAddress = cleanAddr,
                CreatedUtc = now,
                LastUsedUtc = now
            };

            lock (_lock)
            {
                _trustedDevices.Add(entry);
                while (_trustedDevices.Count > MaxTrustedDevices)
                {
                    int oldestIdx = 0;
                    for (int i = 1; i < _trustedDevices.Count; i++)
                    {
                        if (_trustedDevices[i].LastUsedUtc < _trustedDevices[oldestIdx].LastUsedUtc)
                        {
                            oldestIdx = i;
                        }
                    }
                    _trustedDevices.RemoveAt(oldestIdx);
                }
                SaveTrustStoreLocked();
                issuedDevice = entry.Clone();
            }

            RaiseTrustedDevicesChanged();
            return rawToken;
        }

        public AuthResult VerifyTrustToken(
            string clientKey,
            byte[] rawToken,
            string deviceName,
            string transport,
            string remoteAddress,
            out TrustedDeviceInfo matchedDevice)
        {
            matchedDevice = null;
            if (string.IsNullOrEmpty(clientKey)) clientKey = "unknown";

            string candidateHash = (rawToken != null && rawToken.Length == TrustTokenByteLength)
                ? ComputeSha256Hex(rawToken)
                : null;

            bool changed = false;
            AuthResult result;

            lock (_lock)
            {
                DateTime now = DateTime.UtcNow;
                AuthResult lockedResult = CheckLockoutLocked(clientKey, now);
                if (lockedResult != null) return lockedResult;

                TrustedDeviceInfo hit = null;
                if (candidateHash != null)
                {
                    for (int i = 0; i < _trustedDevices.Count; i++)
                    {
                        if (ConstantTimeEquals(_trustedDevices[i].TokenHash, candidateHash))
                        {
                            hit = _trustedDevices[i];
                        }
                    }
                }

                if (hit != null)
                {
                    _failedAttempts.Remove(clientKey);
                    _lockoutUntil.Remove(clientKey);

                    if (!string.IsNullOrWhiteSpace(deviceName))
                    {
                        hit.Name = SanitizeDeviceName(deviceName);
                    }
                    if (!string.IsNullOrWhiteSpace(transport))
                    {
                        hit.LastTransport = transport.Trim();
                    }
                    if (!string.IsNullOrWhiteSpace(remoteAddress))
                    {
                        hit.LastAddress = remoteAddress.Trim();
                    }
                    hit.LastUsedUtc = now;
                    SaveTrustStoreLocked();
                    matchedDevice = hit.Clone();
                    changed = true;
                    result = new AuthResult { Status = AuthStatus.Ok, Detail = 1 };
                }
                else
                {
                    result = RecordFailureLocked(clientKey, now, AuthStatus.NeedPin);
                    if (result.Status == AuthStatus.NeedPin)
                    {
                        result.Detail = 1; // Saved token rejected / unknown
                    }
                }
            }

            if (changed) RaiseTrustedDevicesChanged();
            return result;
        }

        public List<TrustedDeviceInfo> GetTrustedDevices()
        {
            lock (_lock)
            {
                var list = new List<TrustedDeviceInfo>(_trustedDevices.Count);
                foreach (var d in _trustedDevices)
                {
                    list.Add(d.Clone());
                }
                list.Sort((a, b) => b.LastUsedUtc.CompareTo(a.LastUsedUtc));
                return list;
            }
        }

        public bool RevokeTrustedDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            bool removed = false;
            lock (_lock)
            {
                for (int i = _trustedDevices.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_trustedDevices[i].Id, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        _trustedDevices.RemoveAt(i);
                        removed = true;
                    }
                }
                if (removed) SaveTrustStoreLocked();
            }
            if (removed) RaiseTrustedDevicesChanged();
            return removed;
        }

        public int RevokeAllTrustedDevices()
        {
            int count;
            lock (_lock)
            {
                count = _trustedDevices.Count;
                if (count > 0)
                {
                    _trustedDevices.Clear();
                    SaveTrustStoreLocked();
                }
            }
            if (count > 0) RaiseTrustedDevicesChanged();
            return count;
        }

        private AuthResult CheckLockoutLocked(string clientKey, DateTime now)
        {
            DateTime until;
            if (_lockoutUntil.TryGetValue(clientKey, out until))
            {
                if (now < until)
                {
                    int remainingSec = (int)Math.Ceiling((until - now).TotalSeconds);
                    if (remainingSec < 1) remainingSec = 1;
                    if (remainingSec > 255) remainingSec = 255;
                    return new AuthResult { Status = AuthStatus.LockedOut, Detail = (byte)remainingSec };
                }
                _lockoutUntil.Remove(clientKey);
                _failedAttempts[clientKey] = 0;
            }
            return null;
        }

        private AuthResult RecordFailureLocked(string clientKey, DateTime now, AuthStatus failStatus)
        {
            int fails;
            _failedAttempts.TryGetValue(clientKey, out fails);
            fails++;
            _failedAttempts[clientKey] = fails;

            if (fails >= MaxFailedAttempts)
            {
                _lockoutUntil[clientKey] = now.AddSeconds(LockoutSeconds);
                _failedAttempts[clientKey] = 0;
                return new AuthResult { Status = AuthStatus.LockedOut, Detail = (byte)LockoutSeconds };
            }

            int left = MaxFailedAttempts - fails;
            return new AuthResult { Status = failStatus, Detail = (byte)left };
        }

        private void RaiseTrustedDevicesChanged()
        {
            var h = TrustedDevicesChanged;
            if (h != null) h();
        }

        private void LoadOrInitTrustStore()
        {
            lock (_lock)
            {
                bool loaded = false;
                if (!string.IsNullOrEmpty(_trustStorePath) && File.Exists(_trustStorePath))
                {
                    try
                    {
                        string json = File.ReadAllText(_trustStorePath, Encoding.UTF8);
                        loaded = TryParseTrustStoreJson(json);
                    }
                    catch
                    {
                        loaded = false;
                    }
                }

                if (!loaded || _serverIdBytes == null || _serverIdBytes.Length != ServerIdByteLength)
                {
                    _serverIdBytes = new byte[ServerIdByteLength];
                    _rng.GetBytes(_serverIdBytes);
                    _serverId = ToHexLower(_serverIdBytes);
                    if (!loaded) _trustedDevices.Clear();
                    SaveTrustStoreLocked();
                }
            }
        }

        private void SaveTrustStoreLocked()
        {
            if (string.IsNullOrEmpty(_trustStorePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(_trustStorePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string json = SerializeTrustStoreJson();
                string tmp = _trustStorePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(_trustStorePath))
                {
                    File.Delete(_trustStorePath);
                }
                File.Move(tmp, _trustStorePath);
            }
            catch
            {
            }
        }

        private string SerializeTrustStoreJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.AppendFormat("  \"serverId\": \"{0}\",\n", EscapeJson(_serverId ?? ""));
            sb.Append("  \"devices\": [");
            for (int i = 0; i < _trustedDevices.Count; i++)
            {
                var d = _trustedDevices[i];
                sb.Append(i == 0 ? "\n" : ",\n");
                sb.Append("    {\n");
                sb.AppendFormat("      \"id\": \"{0}\",\n", EscapeJson(d.Id ?? ""));
                sb.AppendFormat("      \"name\": \"{0}\",\n", EscapeJson(d.Name ?? "Phone"));
                sb.AppendFormat("      \"tokenHash\": \"{0}\",\n", EscapeJson(d.TokenHash ?? ""));
                sb.AppendFormat("      \"lastTransport\": \"{0}\",\n", EscapeJson(d.LastTransport ?? ""));
                sb.AppendFormat("      \"lastAddress\": \"{0}\",\n", EscapeJson(d.LastAddress ?? ""));
                sb.AppendFormat("      \"createdUtc\": \"{0}\",\n", d.CreatedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                sb.AppendFormat("      \"lastUsedUtc\": \"{0}\"\n", d.LastUsedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
                sb.Append("    }");
            }
            if (_trustedDevices.Count > 0) sb.Append("\n  ");
            sb.Append("]\n}\n");
            return sb.ToString();
        }

        private bool TryParseTrustStoreJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            var root = MiniJson.ParseObject(json);
            if (root == null) return false;

            string sid = MiniJson.GetString(root, "serverId");
            byte[] sidBytes;
            if (!TryParseHex(sid, ServerIdByteLength, out sidBytes))
            {
                return false;
            }

            _serverIdBytes = sidBytes;
            _serverId = ToHexLower(sidBytes);
            _trustedDevices.Clear();

            var devicesObj = MiniJson.GetArray(root, "devices");
            if (devicesObj != null)
            {
                foreach (object item in devicesObj)
                {
                    var map = item as Dictionary<string, object>;
                    if (map == null) continue;
                    string id = MiniJson.GetString(map, "id");
                    string hash = MiniJson.GetString(map, "tokenHash");
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(hash) || hash.Length != 64)
                    {
                        continue;
                    }
                    _trustedDevices.Add(new TrustedDeviceInfo
                    {
                        Id = id,
                        Name = SanitizeDeviceName(MiniJson.GetString(map, "name")),
                        TokenHash = hash.ToLowerInvariant(),
                        LastTransport = MiniJson.GetString(map, "lastTransport") ?? "",
                        LastAddress = MiniJson.GetString(map, "lastAddress") ?? "",
                        CreatedUtc = ParseUtcIso(MiniJson.GetString(map, "createdUtc")),
                        LastUsedUtc = ParseUtcIso(MiniJson.GetString(map, "lastUsedUtc"))
                    });
                }
            }
            return true;
        }

        private static DateTime ParseUtcIso(string raw)
        {
            DateTime dt;
            if (!string.IsNullOrWhiteSpace(raw) &&
                DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
            {
                return dt;
            }
            return DateTime.UtcNow;
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return ToHexLower(sha.ComputeHash(data));
            }
        }

        private static string ToHexLower(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        private static bool TryParseHex(string hex, int expectedBytes, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(hex) || hex.Length != expectedBytes * 2) return false;
            bytes = new byte[expectedBytes];
            for (int i = 0; i < expectedBytes; i++)
            {
                byte b;
                if (!byte.TryParse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                {
                    bytes = null;
                    return false;
                }
                bytes[i] = b;
            }
            return true;
        }

        private string GenerateSixDigitPin()
        {
            byte[] buf = new byte[4];
            uint value;
            uint maxUnbiased = (uint.MaxValue / 1000000U) * 1000000U;
            do
            {
                _rng.GetBytes(buf);
                value = BitConverter.ToUInt32(buf, 0);
            } while (value >= maxUnbiased);

            uint pinNum = value % 1000000U;
            return pinNum.ToString("D6");
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            byte[] ba = Encoding.UTF8.GetBytes(a ?? string.Empty);
            byte[] bb = Encoding.UTF8.GetBytes(b ?? string.Empty);
            int diff = ba.Length ^ bb.Length;
            int min = Math.Min(ba.Length, bb.Length);
            for (int i = 0; i < min; i++)
            {
                diff |= ba[i] ^ bb[i];
            }
            return diff == 0 && ba.Length > 0;
        }

        private static class MiniJson
        {
            public static Dictionary<string, object> ParseObject(string json)
            {
                int idx = 0;
                return ParseValue(json, ref idx) as Dictionary<string, object>;
            }

            public static string GetString(Dictionary<string, object> map, string key)
            {
                object v;
                return map != null && map.TryGetValue(key, out v) ? v as string : null;
            }

            public static List<object> GetArray(Dictionary<string, object> map, string key)
            {
                object v;
                return map != null && map.TryGetValue(key, out v) ? v as List<object> : null;
            }

            private static void SkipWs(string s, ref int idx)
            {
                while (idx < s.Length && char.IsWhiteSpace(s[idx])) idx++;
            }

            private static object ParseValue(string s, ref int idx)
            {
                SkipWs(s, ref idx);
                if (idx >= s.Length) return null;
                char c = s[idx];
                if (c == '{') return ParseObj(s, ref idx);
                if (c == '[') return ParseArr(s, ref idx);
                if (c == '"') return ParseStr(s, ref idx);
                if (c == 't' && s.IndexOf("true", idx, StringComparison.Ordinal) == idx) { idx += 4; return true; }
                if (c == 'f' && s.IndexOf("false", idx, StringComparison.Ordinal) == idx) { idx += 5; return false; }
                if (c == 'n' && s.IndexOf("null", idx, StringComparison.Ordinal) == idx) { idx += 4; return null; }
                int start = idx;
                while (idx < s.Length && ",]} \t\r\n".IndexOf(s[idx]) < 0) idx++;
                return s.Substring(start, idx - start);
            }

            private static Dictionary<string, object> ParseObj(string s, ref int idx)
            {
                var map = new Dictionary<string, object>(StringComparer.Ordinal);
                idx++; // '{'
                while (idx < s.Length)
                {
                    SkipWs(s, ref idx);
                    if (idx >= s.Length) break;
                    if (s[idx] == '}') { idx++; return map; }
                    if (s[idx] != '"') return null;
                    string key = ParseStr(s, ref idx);
                    if (key == null) return null;
                    SkipWs(s, ref idx);
                    if (idx >= s.Length || s[idx] != ':') return null;
                    idx++;
                    object val = ParseValue(s, ref idx);
                    map[key] = val;
                    SkipWs(s, ref idx);
                    if (idx < s.Length && s[idx] == ',') idx++;
                }
                return map;
            }

            private static List<object> ParseArr(string s, ref int idx)
            {
                var list = new List<object>();
                idx++; // '['
                while (idx < s.Length)
                {
                    SkipWs(s, ref idx);
                    if (idx >= s.Length) break;
                    if (s[idx] == ']') { idx++; return list; }
                    list.Add(ParseValue(s, ref idx));
                    SkipWs(s, ref idx);
                    if (idx < s.Length && s[idx] == ',') idx++;
                }
                return list;
            }

            private static string ParseStr(string s, ref int idx)
            {
                if (idx >= s.Length || s[idx] != '"') return null;
                idx++;
                var sb = new StringBuilder();
                while (idx < s.Length)
                {
                    char c = s[idx++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        if (idx >= s.Length) return null;
                        char esc = s[idx++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (idx + 4 > s.Length) return null;
                                int code;
                                if (!int.TryParse(s.Substring(idx, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) return null;
                                sb.Append((char)code);
                                idx += 4;
                                break;
                            default:
                                sb.Append(esc);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return null;
            }
        }
    }
}
