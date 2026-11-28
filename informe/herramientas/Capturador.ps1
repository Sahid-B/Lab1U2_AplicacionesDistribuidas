# Captura la ventana de Antigravity IDE con PrintWindow (sin cursor ni superposiciones).
# Vigila informe/capturas/_cola: por cada archivo NOMBRE.req guarda informe/capturas/NOMBRE.png
param([int]$MinutosMax = 240)
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint f);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int s);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public static IntPtr Find(string part) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => { if (!IsWindowVisible(h)) return true; var sb = new StringBuilder(512); GetWindowText(h, sb, 512);
      if (sb.ToString().Contains(part)) { found = h; return false; } return true; }, IntPtr.Zero);
    return found;
  }
}
"@
[W]::SetProcessDPIAware() | Out-Null
$root = Split-Path $PSScriptRoot -Parent
$cola = Join-Path $root 'capturas\_cola'
$fin = (Get-Date).AddMinutes($MinutosMax)
while ((Get-Date) -lt $fin) {
  if (Test-Path (Join-Path $cola 'stop')) { Remove-Item (Join-Path $cola 'stop'); break }
  foreach ($req in Get-ChildItem $cola -Filter *.req) {
    try {
      $titulo = (Get-Content $req.FullName -Raw -ErrorAction SilentlyContinue)
      if ([string]::IsNullOrWhiteSpace($titulo)) { $titulo = 'Antigravity IDE' } else { $titulo = $titulo.Trim() }
      $h = [W]::Find($titulo)
      if ([W]::IsIconic($h)) { [W]::ShowWindow($h, 3) | Out-Null; Start-Sleep -Milliseconds 2500 }
      $r = New-Object W+RECT; [W]::GetWindowRect($h, [ref]$r) | Out-Null
      $d = New-Object W+RECT; [W]::DwmGetWindowAttribute($h, 9, [ref]$d, 16) | Out-Null
      $w = $r.R - $r.L; $hh = $r.B - $r.T
      $bmp = New-Object System.Drawing.Bitmap $w, $hh
      $g = [System.Drawing.Graphics]::FromImage($bmp); $hdc = $g.GetHdc()
      [W]::PrintWindow($h, $hdc, 2) | Out-Null
      $g.ReleaseHdc($hdc); $g.Dispose()
      $crop = New-Object System.Drawing.Rectangle ($d.L - $r.L), ($d.T - $r.T), ($d.R - $d.L), ($d.B - $d.T)
      $out = $bmp.Clone($crop, $bmp.PixelFormat); $bmp.Dispose()
      $out.Save((Join-Path $root ("capturas\" + $req.BaseName + '.png')), [System.Drawing.Imaging.ImageFormat]::Png); $out.Dispose()
      Set-Content (Join-Path $cola ($req.BaseName + '.done')) 'ok'
    } catch { Set-Content (Join-Path $cola ($req.BaseName + '.done')) ("error: " + $_) }
    Remove-Item $req.FullName
  }
  Start-Sleep -Milliseconds 300
}
