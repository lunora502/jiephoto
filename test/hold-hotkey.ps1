# Holds a global hotkey registration for N seconds on one thread (test helper for the wake suite). ASCII only.
# Exit code 0 = held and released, otherwise the Win32 error from RegisterHotKey.
param(
  [int]$Seconds = 4,
  [uint32]$Mods = 0x0003,   # MOD_CONTROL | MOD_ALT
  [uint32]$Vk = 0x51        # 'Q'
)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class HotkeyHolder {
  [DllImport("user32.dll", SetLastError=true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
  [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
  [DllImport("kernel32.dll")] public static extern void Sleep(uint ms);
  // register + wait + unregister happen on the same thread: a thread hotkey must be released by its own thread
  public static int Hold(uint mods, uint vk, int seconds) {
    if (!RegisterHotKey(IntPtr.Zero, 91, mods, vk)) return Marshal.GetLastWin32Error();
    Sleep((uint)(seconds * 1000));
    UnregisterHotKey(IntPtr.Zero, 91);
    return 0;
  }
}
"@
exit ([HotkeyHolder]::Hold($Mods, $Vk, $Seconds))
