# Starts a process (Smithbox) on its own invisible Windows desktop object (not a virtual desktop): no window appears for the user, no desktop
# switch, no keys sent. The program draws there as usual; screenshots of the remote control come from the program's own framebuffer.
#   start -exe <path> -wd <folder> -args_ "<command line without the exe>" [-hook <dll>]   prints the PID (negative: Win32 error code)
#   test  like start, waits -wait seconds and prints whether the process is still running (troubleshooting)
#   close -procid <pid> [-wait 60]   WM_CLOSE to every window of the process on this desktop; prints gone | running | no-windows (not running here)
# -hook sets DOTNET_STARTUP_HOOKS for the new process (Smithbox.Remote.dll). -deskname changes the desktop object's name (default smithbox-hidden);
# all processes started with the same name share one hidden desktop.
# Example (from WSL): powershell.exe -NoProfile -ExecutionPolicy Bypass -File smithbox-hidden.ps1 start -exe C:\Smithbox\Smithbox.Vulkan.exe -wd C:\Smithbox `
#   -hook C:\Smithbox\Smithbox.Remote.dll -args_ "--remote-port 7783"
param([string]$action,[string]$exe,[string]$wd,[string]$args_,[string]$hook,[int]$procid=0,[int]$wait=60,[string]$deskname='smithbox-hidden')
Add-Type @"
using System; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class H {
  [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] public struct SI { public int cb; public string r; public string desk; public string title; public int x,y,w,h,xc,yc,fill,flags; public short show, res2; public IntPtr res2p, hin, hout, herr; }
  [StructLayout(LayoutKind.Sequential)] public struct PI { public IntPtr hp, ht; public int pid, tid; }
  [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr CreateDesktop(string n, IntPtr d, IntPtr m, int f, uint a, IntPtr sa);
  [DllImport("user32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern IntPtr OpenDesktop(string n, int f, bool i, uint a);
  [DllImport("user32.dll")] public static extern bool SetThreadDesktop(IntPtr d);
  [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr d);
  [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr d, EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inh, uint fl, IntPtr env, string cwd, ref SI si, out PI pi);
  [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
  [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint c);
  public static string Test(string exe, string cmd, string cwd, string desk, uint ms) {
    IntPtr d = CreateDesktop(desk, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
    var si = new SI(); si.cb = Marshal.SizeOf(si); si.desk = "WinSta0\\" + desk; PI pi;
    if (!CreateProcess(exe, "\"" + exe + "\" " + cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, cwd, ref si, out pi)) return "CreateProcess error " + Marshal.GetLastWin32Error();
    uint w = WaitForSingleObject(pi.hp, ms); uint c; GetExitCodeProcess(pi.hp, out c);
    return w == 0 ? "exited, exit code " + c.ToString("X") : "still running after " + ms + " ms (pid " + pi.pid + ")";
  }
  public static int Start(string exe, string cmd, string cwd, string desk) {
    IntPtr d = CreateDesktop(desk, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
    if (d == IntPtr.Zero) return -Marshal.GetLastWin32Error();
    var si = new SI(); si.cb = Marshal.SizeOf(si); si.desk = "WinSta0\\" + desk;
    PI pi;
    if (!CreateProcess(exe, "\"" + exe + "\" " + cmd, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, cwd, ref si, out pi)) return -Marshal.GetLastWin32Error();
    CloseHandle(pi.hp); CloseHandle(pi.ht);
    return pi.pid;
  }
  public static int Close(int pid, string desk) {
    IntPtr d = OpenDesktop(desk, 0, false, 0x10000000); if (d == IntPtr.Zero) return -1;
    SetThreadDesktop(d); int n = 0;
    EnumDesktopWindows(d, (h, l) => { int p; GetWindowThreadProcessId(h, out p); if (p == pid) { PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); n++; } return true; }, IntPtr.Zero);
    CloseDesktop(d); return n;
  }
}
"@
$desk=$deskname
switch($action){
 'start' { if($hook -and (Test-Path $hook)){ $env:DOTNET_STARTUP_HOOKS=$hook }; [H]::Start($exe,$args_,$wd,$desk) }
 'test' { if($hook -and (Test-Path $hook)){ $env:DOTNET_STARTUP_HOOKS=$hook }; [H]::Test($exe,$args_,$wd,$desk,[uint32]($wait*1000)) }
 'close' {
   $n=[H]::Close($procid,$desk)
   if($n -le 0){ 'no-windows'; return }
   $p=Get-Process -Id $procid -ErrorAction SilentlyContinue
   if($p){ [void]$p.WaitForExit($wait*1000); if($p.HasExited){'gone'}else{'running'} } else {'gone'}
 }
}
