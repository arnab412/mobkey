using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace MobKeyCompanion
{
    public sealed class BleGattServer : IDisposable
    {
        public static readonly Guid ServiceUuid = new Guid("7d2e0001-8a4c-4f1b-9c3a-5e7f1a2b3c4d");
        public static readonly Guid RxCharUuid  = new Guid("7d2e0002-8a4c-4f1b-9c3a-5e7f1a2b3c4d");
        public static readonly Guid TxCharUuid  = new Guid("7d2e0003-8a4c-4f1b-9c3a-5e7f1a2b3c4d");

        private readonly SecurityManager _security;
        private readonly ConcurrentDictionary<string, BleClientSession> _sessions =
            new ConcurrentDictionary<string, BleClientSession>(StringComparer.Ordinal);

        private GattServiceProvider _provider;
        private GattLocalCharacteristic _rxChar;
        private GattLocalCharacteristic _txChar;
        private bool _disposed;

        public string StatusSummary { get; private set; }
        public bool IsAdvertising { get; private set; }
        public bool IsPeripheralSupported { get; private set; }
        public bool IsRadioOn { get; private set; }

        public event Action StateChanged;

        private sealed class BleClientSession
        {
            public string Key;
            public string Name;
            public string TrustedDeviceId;
            public bool Authenticated;
            public bool AuthenticatedWithPin;
            public GattSubscribedClient Client;
        }

        public BleGattServer(SecurityManager security)
        {
            _security = security;
            StatusSummary = "Checking Bluetooth adapter...";
        }

        public async Task StartAsync()
        {
            if (_disposed) return;
            StopProvider();

            try
            {
                var adapter = await AwaitWinRt(BluetoothAdapter.GetDefaultAsync()).ConfigureAwait(false);
                if (adapter == null)
                {
                    IsRadioOn = false;
                    IsPeripheralSupported = false;
                    IsAdvertising = false;
                    StatusSummary = "No Bluetooth adapter detected";
                    RaiseStateChanged();
                    return;
                }

                IsPeripheralSupported = adapter.IsPeripheralRoleSupported;
                var radio = await AwaitWinRt(adapter.GetRadioAsync()).ConfigureAwait(false);
                IsRadioOn = (radio != null && radio.State == RadioState.On);

                if (!IsRadioOn)
                {
                    IsAdvertising = false;
                    StatusSummary = IsPeripheralSupported
                        ? "Bluetooth is Off (turn on Bluetooth in Windows)"
                        : "Bluetooth is Off (BLE Peripheral unsupported on this adapter; use Bluetooth Tethering)";
                    RaiseStateChanged();
                    return;
                }

                if (!IsPeripheralSupported)
                {
                    IsAdvertising = false;
                    StatusSummary = "Adapter lacks BLE Peripheral role (use Bluetooth Tethering/PAN)";
                    RaiseStateChanged();
                    return;
                }

                var result = await AwaitWinRt(GattServiceProvider.CreateAsync(ServiceUuid)).ConfigureAwait(false);
                if (result.Error != BluetoothError.Success || result.ServiceProvider == null)
                {
                    IsAdvertising = false;
                    StatusSummary = "BLE GATT error: " + result.Error;
                    RaiseStateChanged();
                    return;
                }

                _provider = result.ServiceProvider;

                var rxParams = new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                    WriteProtectionLevel = GattProtectionLevel.Plain
                };
                var rxRes = await AwaitWinRt(_provider.Service.CreateCharacteristicAsync(RxCharUuid, rxParams)).ConfigureAwait(false);
                if (rxRes.Error != BluetoothError.Success)
                {
                    StatusSummary = "BLE RX characteristic error: " + rxRes.Error;
                    StopProvider();
                    RaiseStateChanged();
                    return;
                }
                _rxChar = rxRes.Characteristic;
                _rxChar.WriteRequested += OnRxWriteRequested;

                var txParams = new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = GattCharacteristicProperties.Notify | GattCharacteristicProperties.Read,
                    ReadProtectionLevel = GattProtectionLevel.Plain
                };
                var txRes = await AwaitWinRt(_provider.Service.CreateCharacteristicAsync(TxCharUuid, txParams)).ConfigureAwait(false);
                if (txRes.Error != BluetoothError.Success)
                {
                    StatusSummary = "BLE TX characteristic error: " + txRes.Error;
                    StopProvider();
                    RaiseStateChanged();
                    return;
                }
                _txChar = txRes.Characteristic;
                _txChar.SubscribedClientsChanged += OnSubscribedClientsChanged;
                _txChar.ReadRequested += OnTxReadRequested;

                _provider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;

                var advParams = new GattServiceProviderAdvertisingParameters
                {
                    IsDiscoverable = true,
                    IsConnectable = true
                };
                _provider.StartAdvertising(advParams);

                IsAdvertising = true;
                StatusSummary = "BLE GATT Advertising (Web Bluetooth ready)";
                RaiseStateChanged();
            }
            catch (Exception ex)
            {
                IsAdvertising = false;
                StatusSummary = "BLE unavailable: " + ex.Message;
                RaiseStateChanged();
            }
        }

        public List<string> GetConnectedClientNames()
        {
            var list = new List<string>();
            foreach (var kv in _sessions)
            {
                if (kv.Value.Authenticated)
                {
                    list.Add((string.IsNullOrEmpty(kv.Value.Name) ? "Bluetooth Device" : kv.Value.Name) + " (BLE)");
                }
            }
            return list;
        }

        public void DisconnectAll()
        {
            foreach (var kv in _sessions)
            {
                kv.Value.Authenticated = false;
                kv.Value.AuthenticatedWithPin = false;
                if (kv.Value.Client != null)
                {
                    NotifyClient(kv.Value.Client, new byte[] { 0x82, 0x01 });
                }
            }
            _sessions.Clear();
            InputInjector.ReleaseAllHeldInputs();
            RaiseStateChanged();
        }

        public void KickTrustedDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return;
            bool kicked = false;
            foreach (var kv in _sessions)
            {
                if (string.Equals(kv.Value.TrustedDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    kv.Value.Authenticated = false;
                    kv.Value.AuthenticatedWithPin = false;
                    kv.Value.TrustedDeviceId = null;
                    if (kv.Value.Client != null)
                    {
                        NotifyClient(kv.Value.Client, new byte[] { 0x82, 0x01 });
                    }
                    BleClientSession removed;
                    _sessions.TryRemove(kv.Key, out removed);
                    kicked = true;
                }
            }
            if (kicked)
            {
                InputInjector.ReleaseAllHeldInputs();
                RaiseStateChanged();
            }
        }

        private void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs args)
        {
            IsAdvertising = args.Status == GattServiceProviderAdvertisementStatus.Started;
            if (!IsAdvertising)
            {
                StatusSummary = "BLE Advertising stopped (" + args.Error + ")";
            }
            RaiseStateChanged();
        }

        private void OnSubscribedClientsChanged(GattLocalCharacteristic sender, object args)
        {
            var current = new HashSet<string>(StringComparer.Ordinal);
            foreach (var sub in sender.SubscribedClients)
            {
                string key = sub.Session.DeviceId.Id;
                current.Add(key);
                var session = _sessions.GetOrAdd(key, k => new BleClientSession
                {
                    Key = k,
                    Name = "BLE Device",
                    Authenticated = false,
                    Client = sub
                });
                session.Client = sub;
                if (!session.Authenticated)
                {
                    NotifyClient(sub, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0));
                }
            }

            bool removedAny = false;
            foreach (var key in _sessions.Keys)
            {
                if (!current.Contains(key))
                {
                    BleClientSession removed;
                    if (_sessions.TryRemove(key, out removed))
                    {
                        removedAny = true;
                    }
                }
            }

            if (removedAny)
            {
                InputInjector.ReleaseAllHeldInputs();
                RaiseStateChanged();
            }
        }

        private async void OnTxReadRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var req = await AwaitWinRt(args.GetRequestAsync()).ConfigureAwait(false);
                if (req != null)
                {
                    string key = args.Session.DeviceId.Id;
                    BleClientSession sess;
                    bool authed = _sessions.TryGetValue(key, out sess) && sess.Authenticated;
                    byte detail = (authed && !sess.AuthenticatedWithPin) ? (byte)1 : (byte)0;
                    byte[] payload = _security.BuildAuthStatusPacket(authed ? AuthStatus.Ok : AuthStatus.NeedPin, detail);
                    req.RespondWithValue(ToBuffer(payload));
                }
            }
            catch
            {
            }
            finally
            {
                deferral.Complete();
            }
        }

        private async void OnRxWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var req = await AwaitWinRt(args.GetRequestAsync()).ConfigureAwait(false);
                if (req == null) return;

                byte[] data = ToBytes(req.Value);
                string key = args.Session.DeviceId.Id;
                var session = _sessions.GetOrAdd(key, k => new BleClientSession
                {
                    Key = k,
                    Name = "BLE Device",
                    Authenticated = false
                });
                if (session.Client == null && _txChar != null)
                {
                    foreach (var sub in _txChar.SubscribedClients)
                    {
                        if (string.Equals(sub.Session.DeviceId.Id, key, StringComparison.Ordinal))
                        {
                            session.Client = sub;
                            break;
                        }
                    }
                }

                if (data.Length > 0)
                {
                    byte op = data[0];
                    if (op == 0x10) // Auth: [0x10, ...pin|name]
                    {
                        string raw = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                        string pin = raw;
                        int sep = raw.IndexOf('|');
                        if (sep >= 0)
                        {
                            pin = raw.Substring(0, sep);
                            string name = raw.Substring(sep + 1).Trim();
                            if (!string.IsNullOrEmpty(name)) session.Name = SecurityManager.SanitizeDeviceName(name);
                        }
                        var authRes = _security.VerifyPin("ble:" + key, pin);
                        session.Authenticated = authRes.Success;
                        session.AuthenticatedWithPin = authRes.Success;
                        session.TrustedDeviceId = null;
                        if (session.Client != null)
                        {
                            NotifyClient(session.Client, _security.BuildAuthStatusPacket(authRes.Status, authRes.Detail));
                        }
                        RaiseStateChanged();
                    }
                    else if (op == 0x12) // Token Auth: [0x12, ...16-byte token, ...optional utf8 name]
                    {
                        byte[] token = null;
                        string devName = null;
                        if (data.Length >= 1 + SecurityManager.TrustTokenByteLength)
                        {
                            token = new byte[SecurityManager.TrustTokenByteLength];
                            System.Buffer.BlockCopy(data, 1, token, 0, SecurityManager.TrustTokenByteLength);
                            int nameOffset = 1 + SecurityManager.TrustTokenByteLength;
                            if (data.Length > nameOffset)
                            {
                                string rawName = Encoding.UTF8.GetString(data, nameOffset, data.Length - nameOffset);
                                if (!string.IsNullOrWhiteSpace(rawName))
                                {
                                    devName = SecurityManager.SanitizeDeviceName(rawName);
                                }
                            }
                        }

                        TrustedDeviceInfo matched;
                        var authRes = _security.VerifyTrustToken("ble:" + key, token, devName, "BLE", key, out matched);
                        session.Authenticated = authRes.Success;
                        session.AuthenticatedWithPin = false;
                        if (authRes.Success && matched != null)
                        {
                            session.TrustedDeviceId = matched.Id;
                            session.Name = matched.Name;
                        }
                        else
                        {
                            session.TrustedDeviceId = null;
                        }
                        if (session.Client != null)
                        {
                            NotifyClient(session.Client, _security.BuildAuthStatusPacket(authRes.Status, authRes.Detail));
                        }
                        RaiseStateChanged();
                    }
                    else if (op == 0x13) // Trust Request: [0x13, ...optional utf8 name]
                    {
                        if (!session.Authenticated)
                        {
                            if (session.Client != null)
                            {
                                NotifyClient(session.Client, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0));
                            }
                        }
                        else if (session.AuthenticatedWithPin && string.IsNullOrEmpty(session.TrustedDeviceId))
                        {
                            string reqName = session.Name;
                            if (data.Length > 1)
                            {
                                string rawName = Encoding.UTF8.GetString(data, 1, data.Length - 1);
                                if (!string.IsNullOrWhiteSpace(rawName))
                                {
                                    reqName = SecurityManager.SanitizeDeviceName(rawName);
                                }
                            }

                            TrustedDeviceInfo issued;
                            byte[] rawToken = _security.IssueTrustToken(reqName, "BLE", key, out issued);
                            session.TrustedDeviceId = issued.Id;
                            session.Name = issued.Name;

                            if (session.Client != null)
                            {
                                byte[] resp = new byte[1 + rawToken.Length];
                                resp[0] = 0x83;
                                System.Buffer.BlockCopy(rawToken, 0, resp, 1, rawToken.Length);
                                NotifyClient(session.Client, resp);
                            }
                            RaiseStateChanged();
                        }
                    }
                    else if (op == 0x11 && data.Length >= 5) // Ping
                    {
                        if (session.Client != null)
                        {
                            byte[] pong = new byte[5];
                            pong[0] = 0x81;
                            Array.Copy(data, 1, pong, 1, 4);
                            NotifyClient(session.Client, pong);
                        }
                    }
                    else if (session.Authenticated)
                    {
                        InputInjector.ExecutePacket(data);
                    }
                    else if (session.Client != null)
                    {
                        NotifyClient(session.Client, _security.BuildAuthStatusPacket(AuthStatus.NeedPin, 0));
                    }
                }

                if (req.Option == GattWriteOption.WriteWithResponse)
                {
                    req.Respond();
                }
            }
            catch
            {
            }
            finally
            {
                deferral.Complete();
            }
        }

        private async void NotifyClient(GattSubscribedClient client, byte[] payload)
        {
            try
            {
                if (_txChar == null || client == null) return;
                await AwaitWinRt(_txChar.NotifyValueAsync(ToBuffer(payload), client)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        internal static Task<T> AwaitWinRt<T>(IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            if (op == null)
            {
                tcs.SetResult(default(T));
                return tcs.Task;
            }

            op.Completed = (asyncInfo, status) =>
            {
                try
                {
                    if (status == AsyncStatus.Completed)
                    {
                        tcs.TrySetResult(asyncInfo.GetResults());
                    }
                    else if (status == AsyncStatus.Canceled)
                    {
                        tcs.TrySetCanceled();
                    }
                    else
                    {
                        Exception err = null;
                        try { err = asyncInfo.ErrorCode; } catch { }
                        tcs.TrySetException(err ?? new InvalidOperationException("WinRT async operation failed (" + status + ")."));
                    }
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            };

            return tcs.Task;
        }

        internal static IBuffer ToBuffer(byte[] data)
        {
            using (var writer = new DataWriter())
            {
                if (data != null && data.Length > 0)
                {
                    writer.WriteBytes(data);
                }
                return writer.DetachBuffer();
            }
        }

        internal static byte[] ToBytes(IBuffer buffer)
        {
            if (buffer == null || buffer.Length == 0) return new byte[0];
            using (var reader = DataReader.FromBuffer(buffer))
            {
                uint len = reader.UnconsumedBufferLength;
                if (len == 0) return new byte[0];
                byte[] bytes = new byte[len];
                reader.ReadBytes(bytes);
                return bytes;
            }
        }

        private void RaiseStateChanged()
        {
            var h = StateChanged;
            if (h != null) h();
        }

        private void StopProvider()
        {
            try
            {
                if (_provider != null)
                {
                    _provider.AdvertisementStatusChanged -= OnAdvertisementStatusChanged;
                    try { _provider.StopAdvertising(); } catch { }
                    _provider = null;
                }
            }
            catch
            {
            }
            _rxChar = null;
            _txChar = null;
            IsAdvertising = false;
        }

        public void Dispose()
        {
            _disposed = true;
            DisconnectAll();
            StopProvider();
        }
    }
}
