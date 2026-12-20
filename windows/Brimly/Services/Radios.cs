using Windows.Devices.Radios;
using Brimly.Notch;

namespace Brimly.Services;

/// Wi‑Fi and Bluetooth on/off for the two small toggles at the top of the open notch (Windows
/// only). Uses Windows' own radio switches, the same ones as the quick settings panel. Turning
/// Wi‑Fi off disconnects you from the internet, just like the quick settings button does.
public sealed class Radios
{
    public static Radios Shared { get; } = new();
    Radio? wifi, bt;
    bool started, allowed;
    public bool WifiOn => wifi?.State == RadioState.On;
    public bool BluetoothOn => bt?.State == RadioState.On;
    public bool HasWifi => wifi != null;
    public bool HasBluetooth => bt != null;
    public bool Busy { get; private set; }

    public async Task Start()
    {
        if (started) return;
        started = true;
        try
        {
            allowed = await Radio.RequestAccessAsync() == RadioAccessStatus.Allowed;
            if (!allowed) { Checks.Set("Wi‑Fi/Bluetooth toggles", "Windows didn't allow Brimly to switch radios"); return; }
            foreach (var r in await Radio.GetRadiosAsync())
            {
                if (r.Kind == RadioKind.WiFi && wifi == null) wifi = r;
                else if (r.Kind == RadioKind.Bluetooth && bt == null) bt = r;
                else continue;
                r.StateChanged += (_, _) => Ui.OnUI(() => NotchModel.Shared.Notify());
            }
            Checks.Set("Wi‑Fi/Bluetooth toggles", $"Wi‑Fi {(wifi != null ? wifi.State.ToString() : "not found")}, Bluetooth {(bt != null ? bt.State.ToString() : "not found")}");
        }
        catch (Exception e) { Checks.Set("Wi‑Fi/Bluetooth toggles", "FAILED: " + e.Message); Log.Warn("Radios: " + e); }
        Ui.OnUI(() => NotchModel.Shared.Notify());
    }

    public async void Toggle(RadioKind kind)
    {
        var r = kind == RadioKind.WiFi ? wifi : bt;
        string name = kind == RadioKind.WiFi ? "Wi‑Fi" : "Bluetooth";
        var m = NotchModel.Shared;
        if (r == null)
        {
            m.Show(new LiveActivity { Key = "radio", Icon = kind == RadioKind.WiFi ? G.WifiOff : G.Bluetooth, Color = C.Gray, Title = name + " not found", Detail = allowed ? "This PC has none" : "Not allowed", Duration = 2.5 });
            return;
        }
        if (Busy) return;
        Busy = true;
        try
        {
            var to = r.State == RadioState.On ? RadioState.Off : RadioState.On;
            var res = await r.SetStateAsync(to);
            if (res != RadioAccessStatus.Allowed)
                m.Show(new LiveActivity { Key = "radio", Icon = kind == RadioKind.WiFi ? G.Wifi : G.Bluetooth, Color = C.Orange, Title = $"Couldn't turn {name} {(to == RadioState.On ? "on" : "off")}", Detail = "Try quick settings", Duration = 3 });
            Log.Info($"{name} → {to} ({res})");
        }
        catch (Exception e) { Log.Warn($"Toggle {name}: {e.Message}"); }
        finally { Busy = false; m.Notify(); }
    }
}
