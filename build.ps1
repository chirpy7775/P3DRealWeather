# Builds P3DRealWeather.exe (single portable exe). Requires: Roslyn csc (Microsoft.Net.Compilers.Toolset) and the P3D v4 SDK managed SimConnect dll.
param([string]$Csc = "$PSScriptRoot\roslyn\tasks\net472\csc.exe",
      [string]$SimConnect = "$PSScriptRoot\LockheedMartin.Prepar3D.SimConnect.dll",
      [string]$Target = "winexe", [string]$Out = "$PSScriptRoot\P3DRealWeather.exe")
$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$src = Get-ChildItem "$PSScriptRoot\src\*.cs" | ForEach-Object { $_.FullName }
& $Csc -nologo -optimize+ -platform:x64 -target:$Target -langversion:7.3 -out:$Out `
  -r:$SimConnect -r:"$fw\System.Web.Extensions.dll" -r:System.Windows.Forms.dll -r:System.Drawing.dll -r:System.Core.dll `
  "-resource:$SimConnect,LockheedMartin.Prepar3D.SimConnect.dll" "-resource:$PSScriptRoot\src\climate.bin,climate.bin" $src
exit $LASTEXITCODE
