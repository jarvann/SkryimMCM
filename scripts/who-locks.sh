#!/usr/bin/env bash
# Which Windows processes have a file open (Restart Manager), e.g. whether the game holds SkyLinkAI.esp.
#   scripts/who-locks.sh ['L:\SteamLibrary\steamapps\common\Skyrim Special Edition\Data\SkyLinkAI.esp']
# Prints "<count>: <pid> <app>; ...". Runs PowerShell inline (no temp .ps1: Norton flags those).
file="${1:-L:\SteamLibrary\steamapps\common\Skyrim Special Edition\Data\SkyLinkAI.esp}"
read -r -d "" ps <<'EOF'
$code = @"
using System; using System.Runtime.InteropServices; using System.Collections.Generic;
public static class RM {
 [StructLayout(LayoutKind.Sequential)] struct UNIQUE_PROCESS { public int dwProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime; }
 [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct INFO { public UNIQUE_PROCESS Process; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string AppName; [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string Svc; public int AppType; public uint AppStatus; public uint TSSessionId; [MarshalAs(UnmanagedType.Bool)] public bool Restartable; }
 [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] static extern int RmStartSession(out uint h, int f, string key);
 [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint h);
 [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] static extern int RmRegisterResources(uint h, uint n, string[] files, uint a, IntPtr b, uint c, string[] d);
 [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint h, out uint needed, ref uint n, [In, Out] INFO[] info, ref uint reasons);
 public static string Who(string path) {
  uint h; RmStartSession(out h, 0, Guid.NewGuid().ToString());
  try { RmRegisterResources(h, 1, new[]{path}, 0, IntPtr.Zero, 0, null);
   uint need=0, n=0, r=0; RmGetList(h, out need, ref n, null, ref r);
   var arr = new INFO[need]; n = need; RmGetList(h, out need, ref n, arr, ref r);
   var s = new List<string>(); foreach (var i in arr) s.Add(i.Process.dwProcessId + " " + i.AppName); return need + ": " + string.Join("; ", s);
  } finally { RmEndSession(h); } } }
"@
Add-Type -TypeDefinition $code
[RM]::Who($env:WHO_LOCKS_FILE)
EOF
WHO_LOCKS_FILE="$file" WSLENV=WHO_LOCKS_FILE powershell.exe -NoProfile -Command "$ps"
