  //\\   OmenMon: Hardware Monitoring & Control Utility
 //  \\  Copyright © 2023-2024 Piotr Szczepański * License: GPL3
     //  https://omenmon.github.io/

using System;
using Microsoft.Management.Infrastructure;
using OmenMon.Hardware.Bios;
using OmenMon.Library;

namespace OmenMon.AppGui {

    // Scales the keyboard backlight colors to follow the built-in display brightness
    // Works in the background off the tray timer, whether the main window is open or not
    public class GuiKbdSync : IDisposable {

#region Data
        // WMI query for the current brightness of the built-in display
        private const string WMI_NAMESPACE = "root\\wmi";
        private const string WMI_QUERY =
            "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE";

        // After a failed brightness query, wait this many ticks before retrying
        private const int RETRY_TICKS = 30;

        // Re-send the colors every this many ticks even if the brightness has not changed,
        // in case the firmware reset them (for example, after sleep or a lid close)
        private const int RESEND_TICKS = 30;

        // Parent class reference
        private GuiTray Context;

        // CIM session for the brightness query
        private CimSession Session;

        // Full-brightness colors chosen by the user, in the same format as GuiKbd uses
        private int[] BaseColors;

        // Last brightness level applied [%], or -1 to force the next update
        private int LastLevel = -1;

        // Tick counters
        private int RetryTick;
        private int ResendTick;

        // Whether the keyboard supports backlight colors at all
        public bool IsSupported { get; private set; }

        // Whether the sync is supported and turned on
        public bool IsEnabled { get { return this.IsSupported && Config.KbdBrightnessSync; } }
#endregion

#region Initialization & Disposal
        // Constructs an instance
        public GuiKbdSync(GuiTray context) {

            this.Context = context;

            try {
                this.IsSupported = Context.Op.Platform.System.GetKbdBacklightSupport()
                    && Context.Op.Platform.System.GetKbdColorSupport();
            } catch {
                this.IsSupported = false;
            }

            if(!this.IsSupported)
                return;

            // Start from the saved full-brightness colors if the sync was on,
            // as the keyboard itself might still be showing dimmed ones
            this.BaseColors = null;
            if(Config.KbdBrightnessSync && Config.KbdBrightnessSyncColor != "") {
                try {
                    this.BaseColors = GetArray(new BiosData.ColorTable(Config.KbdBrightnessSyncColor));
                } catch { }
            }

            // Otherwise, take whatever the keyboard currently shows
            if(this.BaseColors == null)
                this.BaseColors = GetArray(Context.Op.Platform.System.GetKbdColor());

        }

        // Closes the CIM session
        public void Dispose() {
            if(this.Session != null) {
                try {
                    this.Session.Dispose();
                } catch { }
                this.Session = null;
            }
        }
#endregion

#region Colors
        // Converts a color table into an array in the format GuiKbd uses
        public static int[] GetArray(BiosData.ColorTable colorTable) {
            int[] color = new int[4];
            for(int i = 0; i < 4; i++)
                color[i] = (int) colorTable.Zone[i].ValueReverse;
            return color;
        }

        // Converts a color array into a parameter string, Right:Middle:Left:Wasd
        private static string GetParam(int[] color) {
            return Conv.GetColorString(color[(int) BiosData.KbdZone.Right])
                + ":" + Conv.GetColorString(color[(int) BiosData.KbdZone.Middle])
                + ":" + Conv.GetColorString(color[(int) BiosData.KbdZone.Left])
                + ":" + Conv.GetColorString(color[(int) BiosData.KbdZone.Wasd]);
        }

        // Retrieves a copy of the full-brightness colors
        public int[] GetBase() {
            return (int[]) this.BaseColors.Clone();
        }

        // Retrieves the full-brightness colors as a color table
        public BiosData.ColorTable GetBaseTable() {
            return new BiosData.ColorTable(this.BaseColors, true);
        }

        // Stores new full-brightness colors, and saves them if the sync is on
        private void SetBase(int[] color) {
            this.BaseColors = (int[]) color.Clone();
            if(this.IsEnabled) {
                string param = GetParam(this.BaseColors);
                if(Config.KbdBrightnessSyncColor != param) {
                    Config.KbdBrightnessSyncColor = param;
                    Config.Save();
                }
            }
        }

        // Records the colors the user chose and returns what should actually
        // be sent to the keyboard: the same colors, dimmed if the sync is on
        public BiosData.ColorTable Apply(int[] color) {

            // Without support, just pass the colors through
            if(!this.IsSupported)
                return new BiosData.ColorTable(color, true);

            SetBase(color);

            // Pass the colors through as they are if the sync is off
            if(!this.IsEnabled)
                return new BiosData.ColorTable(color, true);

            // Dim to the current brightness level (or the last known one)
            int level = GetLevel();
            if(level < 0)
                level = this.LastLevel < 0 ? 100 : this.LastLevel;
            this.LastLevel = level;

            return new BiosData.ColorTable(Scale(color, level), true);

        }

        // Scales the red, green and blue values of each color by a brightness level [%]
        public static int[] Scale(int[] color, int level) {

            // Respect the configured minimum and keep within range
            if(level < Config.KbdBrightnessSyncMin)
                level = Config.KbdBrightnessSyncMin;
            if(level > 100)
                level = 100;

            int[] result = new int[color.Length];
            for(int i = 0; i < color.Length; i++) {
                int c = color[i];
                int a = (c >> 24) & 0xFF;
                int x = (((c >> 16) & 0xFF) * level + 50) / 100;
                int y = (((c >> 8) & 0xFF) * level + 50) / 100;
                int z = ((c & 0xFF) * level + 50) / 100;
                result[i] = (a << 24) | (x << 16) | (y << 8) | z;
            }

            return result;

        }
#endregion

#region Brightness
        // Retrieves the current brightness of the built-in display [%],
        // or -1 if it cannot be read (for example, on an external monitor only)
        public int GetLevel() {
            try {

                if(this.Session == null)
                    this.Session = CimSession.Create(null);

                foreach(CimInstance instance in this.Session.QueryInstances(WMI_NAMESPACE, "WQL", WMI_QUERY))
                    using(instance)
                        return Convert.ToInt32(instance.CimInstanceProperties["CurrentBrightness"].Value);

            } catch { }

            return -1;
        }
#endregion

#region Operation
        // Turns the sync on or off
        public void SetEnabled(bool flag) {

            if(!this.IsSupported || Config.KbdBrightnessSync == flag)
                return;

            if(flag) {

                // The sync was off, so the keyboard shows the full-brightness colors:
                // take them as the starting point (unless the main window knows better)
                this.BaseColors = this.Context.FormMain != null && this.Context.FormMain.Kbd != null ?
                    (int[]) this.Context.FormMain.Kbd.GetColors().Clone()
                    : GetArray(Context.Op.Platform.System.GetKbdColor());

                Config.KbdBrightnessSync = true;
                Config.KbdBrightnessSyncColor = GetParam(this.BaseColors);
                Config.Save();

                // Apply the current brightness straight away
                this.LastLevel = -1;
                this.RetryTick = 0;
                Update();

            } else {

                Config.KbdBrightnessSync = false;
                Config.Save();

                // Restore the full-brightness colors
                Context.Op.Platform.System.SetKbdColor(GetBaseTable());
                this.LastLevel = -1;

            }

        }

        // Checks the display brightness and updates the keyboard if needed
        // This method is called periodically by the tray timer
        public void Update() {

            if(!this.IsEnabled)
                return;

            // Back off for a while after a failed query
            if(this.RetryTick > 0) {
                this.RetryTick--;
                return;
            }

            int level = GetLevel();
            if(level < 0) {
                this.RetryTick = RETRY_TICKS;
                return;
            }

            // Only send the colors if the level changed, or every so often regardless
            if(level == this.LastLevel && ++this.ResendTick < RESEND_TICKS)
                return;

            this.ResendTick = 0;
            this.LastLevel = level;

            try {
                Context.Op.Platform.System.SetKbdColor(
                    new BiosData.ColorTable(Scale(this.BaseColors, level), true));
            } catch { }

        }
#endregion

    }

}
