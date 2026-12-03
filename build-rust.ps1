#requires -Version 5.1
<#
.SYNOPSIS
  Windows 11 一鍵編譯 VRCFaceTracking 的 Rust 原生模組 (native/vrcft-mutation)。

.DESCRIPTION
  1. 檢查／安裝 C++ Build Tools、Rust (rustup)
  2. cargo build --release
  3. cargo test --release (可略過)
  4. 載入編好的 DLL，核對 ABI 版本／結構大小是否與 C# 端常數一致
     (不一致時 C# 會「悄悄退回託管版」，所以這一步很重要)
  5. 選用：dotnet publish，並對發佈資料夾裡的 DLL 再驗證一次

  請把這個檔案放在專案根目錄 (與 VRCFaceTracking.sln 同一層) 再執行。

.PARAMETER SkipTests
  跳過 cargo test。
.PARAMETER Bench
  編譯完成後執行效能量測範例。
.PARAMETER Publish
  編譯完 Rust 後，接著 dotnet publish (win-x64) 到 .\publish\windows。
.PARAMETER Clean
  先執行 cargo clean (改過原始碼但 cargo 沒重新編譯時使用)。
.PARAMETER Release
  「發布版」模式：略過測試、安靜輸出 (只顯示錯誤)、不產生 .pdb 除錯符號，
  並 dotnet publish 到 .\publish\release。等同 -SkipTests -Publish -Quiet。
.PARAMETER Quiet
  壓低編譯器輸出 (cargo -q；dotnet 只顯示錯誤)，不印數百行警告。
.PARAMETER NoInstall
  缺工具時只提示，不自動用 winget 安裝。
#>
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$Bench,
    [switch]$Publish,
    [switch]$Clean,
    [switch]$Release,
    [switch]$Quiet,
    [switch]$NoInstall
)

if ($Release) { $SkipTests = $true; $Publish = $true; $Quiet = $true }

$ErrorActionPreference = 'Stop'
$MinRust  = [version]'1.85.0'
$Root     = $PSScriptRoot
$Crate    = Join-Path $Root 'native\vrcft-mutation'
$Manifest = Join-Path $Crate 'Cargo.toml'
$DllPath  = Join-Path $Crate 'target\release\vrcft_mutation.dll'
$CsMutation    = Join-Path $Root 'VRCFaceTracking.Core\Params\Data\Mutation\NativeMutation.cs'
$CsPassthrough = Join-Path $Root 'VRCFaceTracking.Core\Services\NativePassthrough.cs'

function Step($msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }
function Ok($msg)   { Write-Host "    [OK] $msg" -ForegroundColor Green }
function Warn($msg) { Write-Host "    [!]  $msg" -ForegroundColor Yellow }

function Refresh-Path {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user    = [Environment]::GetEnvironmentVariable('Path', 'User')
    $cargo   = Join-Path $env:USERPROFILE '.cargo\bin'
    $env:Path = "$machine;$user;$cargo"
}

function Run {
    param([string]$Exe, [string[]]$ArgList)
    Write-Host "    > $Exe $($ArgList -join ' ')" -ForegroundColor DarkGray
    & $Exe @ArgList
    if ($LASTEXITCODE -ne 0) { throw "$Exe 失敗 (結束碼 $LASTEXITCODE)" }
}

function Has($name) { [bool](Get-Command $name -ErrorAction SilentlyContinue) }

function Is-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal $id).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

# 從 C# 原始碼抓常數 (抓不到就直接報錯，避免拿過期的假設去比對)
function Get-CsConst([string]$Text, [string]$Pattern, [string]$What) {
    $m = [regex]::Match($Text, $Pattern)
    if (-not $m.Success) { throw "在 C# 原始碼找不到 $What，驗證腳本可能需要更新。" }
    return $m
}

# 載入指定資料夾的 vrcft_mutation.dll，核對它回報的 ABI 與 C# 端期待的是否一致。
# 不一致 = 執行時 C# 會悄悄退回託管版，所以這裡視為失敗。
function Test-NativeAbi([string]$DllDir) {
    if (-not [Environment]::Is64BitProcess) {
        Warn '目前是 32 位元 PowerShell，略過 ABI 驗證 (DLL 是 64 位元)。'
        return
    }
    if (-not (Test-Path (Join-Path $DllDir 'vrcft_mutation.dll'))) {
        throw "在 $DllDir 找不到 vrcft_mutation.dll"
    }

    $t1 = Get-Content $CsMutation -Raw
    $t2 = Get-Content $CsPassthrough -Raw
    $m1 = Get-CsConst $t1 'AbiVersion\s*=\s*(\d+)' 'NativeMutation.AbiVersion'
    $mAdj = Get-CsConst $t1 'AdjustConfigLength\s*=\s*\((\d+)\s*\+\s*(\d+)\)\s*\*\s*(\d+)' 'AdjustConfigLength'
    $m2 = Get-CsConst $t2 'AbiVersion\s*=\s*(\d+)' 'NativePassthrough.AbiVersion'
    $m3 = Get-CsConst $t2 'StatsSize\s*=\s*(\d+)' 'NativePassthrough.StatsSize'
    $expMutAbi = [uint32]$m1.Groups[1].Value
    $expAdjLen = [uint32](([int]$mAdj.Groups[1].Value + [int]$mAdj.Groups[2].Value) * [int]$mAdj.Groups[3].Value)
    $expPtAbi  = [uint32]$m2.Groups[1].Value
    $expStats  = [uint32]$m3.Groups[1].Value

    $typeName = 'VrcftProbe' + [guid]::NewGuid().ToString('N')
    $src = @'
using System;
using System.Runtime.InteropServices;
public static class __NAME__ {
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetDllDirectory(string path);
    [DllImport("vrcft_mutation")] public static extern uint vrcft_abi_version();
    [DllImport("vrcft_mutation")] public static extern uint vrcft_shape_count();
    [DllImport("vrcft_mutation")] public static extern uint vrcft_adjust_config_len();
    [DllImport("vrcft_mutation")] public static extern uint vrcft_pt_abi_version();
    [DllImport("vrcft_mutation")] public static extern uint vrcft_pt_stats_size();
}
'@
    $src = $src.Replace('__NAME__', $typeName)
    Add-Type -TypeDefinition $src
    $probe = [type]$typeName

    $full = (Resolve-Path $DllDir).Path
    $env:Path = "$full;$env:Path"
    [void]$probe::SetDllDirectory($full)

    try {
        $got = [ordered]@{
            'vrcft_abi_version'       = @($probe::vrcft_abi_version(),       $expMutAbi)
            'vrcft_adjust_config_len' = @($probe::vrcft_adjust_config_len(), $expAdjLen)
            'vrcft_pt_abi_version'    = @($probe::vrcft_pt_abi_version(),    $expPtAbi)
            'vrcft_pt_stats_size'     = @($probe::vrcft_pt_stats_size(),     $expStats)
        }
        $shapes = $probe::vrcft_shape_count()
    }
    catch {
        throw "無法呼叫 DLL 匯出函式 ($($_.Exception.Message))。DLL 與 C# 端的介面可能不相容。"
    }
    finally {
        [void]$probe::SetDllDirectory($null)
    }

    $bad = @()
    foreach ($k in $got.Keys) {
        $v = $got[$k]
        if ($v[0] -eq $v[1]) { Ok ("{0,-26} DLL={1}  C#={2}" -f $k, $v[0], $v[1]) }
        else {
            Write-Host ("    [X]  {0,-26} DLL={1}  C#={2}  <-- 不一致" -f $k, $v[0], $v[1]) -ForegroundColor Red
            $bad += $k
        }
    }
    Write-Host ("    [i]  vrcft_shape_count      DLL={0} (C# 會與 UnifiedExpressions.Max 比對，此處無法驗證)" -f $shapes) -ForegroundColor DarkGray

    if ($bad.Count -gt 0) {
        throw ("ABI 不一致 ({0})：執行時 C# 會悄悄退回託管版。" -f ($bad -join ', '))
    }
}

try {
    # ---------------------------------------------------------------- 0. 位置
    Step '檢查專案位置'
    if (-not (Test-Path $Manifest)) {
        throw "找不到 $Manifest。請把本腳本放在專案根目錄 (與 VRCFaceTracking.sln 同層)。"
    }
    Ok $Crate

    if (-not [Environment]::Is64BitOperatingSystem) {
        throw '專案發佈目標是 win-x64，需要 64 位元 Windows。'
    }

    # ---------------------------------------------------------------- 1. MSVC
    Step '檢查 C++ Build Tools (MSVC 連結器)'
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $vsPath = $null
    if (Test-Path $vswhere) {
        $vsPath = & $vswhere -latest -products * `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -property installationPath
    }
    if ($vsPath) {
        Ok "已安裝：$vsPath"
    }
    else {
        Warn '找不到含 C++ 工具的 Visual Studio / Build Tools。'
        if ($NoInstall -or -not (Has 'winget')) {
            throw '請手動安裝「Visual Studio Build Tools」並勾選「使用 C++ 的桌面開發」，再重新執行。'
        }
        if (-not (Is-Admin)) {
            throw '安裝 Build Tools 需要系統管理員權限。請用「以系統管理員身分執行」開啟終端機後重跑。'
        }
        Write-Host '    正在用 winget 安裝 Build Tools (檔案大，需數分鐘)...'
        Run 'winget' @('install', '--id', 'Microsoft.VisualStudio.2022.BuildTools', '-e',
            '--accept-package-agreements', '--accept-source-agreements',
            '--override', '--passive --wait --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended')
        Ok 'Build Tools 安裝完成'
    }

    # ---------------------------------------------------------------- 2. Rust
    Step '檢查 Rust 工具鏈'
    Refresh-Path
    if (-not (Has 'cargo')) {
        Warn '找不到 cargo。'
        if ($NoInstall -or -not (Has 'winget')) {
            throw '請到 https://rustup.rs 安裝 Rust 後重跑。'
        }
        Run 'winget' @('install', '--id', 'Rustlang.Rustup', '-e',
            '--accept-package-agreements', '--accept-source-agreements')
        Refresh-Path
        if (-not (Has 'cargo')) {
            throw 'Rust 已安裝，但目前視窗找不到 cargo。請關閉並重新開啟終端機後再執行本腳本。'
        }
    }

    # 確保使用 64 位元 MSVC 工具鏈
    if (Has 'rustup') {
        Run 'rustup' @('default', 'stable-x86_64-pc-windows-msvc')
    }

    $verText = (& rustc --version)
    if ($verText -notmatch '(\d+\.\d+\.\d+)') { throw "無法解析 Rust 版本：$verText" }
    $cur = [version]$Matches[1]
    if ($cur -lt $MinRust) {
        Warn "Rust $cur 低於需求的 $MinRust，嘗試更新..."
        Run 'rustup' @('update', 'stable')
        $verText = (& rustc --version)
    }
    Ok $verText

    # ---------------------------------------------------------------- 3. Build
    if ($Clean) {
        Step 'cargo clean'
        Run 'cargo' @('clean', '--manifest-path', $Manifest)
    }

    Step 'cargo build --release'
    $cargoArgs = @('build', '--release')
    if ($Quiet) { $cargoArgs += '-q' }
    Run 'cargo' ($cargoArgs + @('--manifest-path', $Manifest))

    if (-not (Test-Path $DllPath)) { throw "編譯完成但找不到 $DllPath" }
    $size = [math]::Round((Get-Item $DllPath).Length / 1KB, 1)
    Ok "$DllPath ($size KB)"

    # ---------------------------------------------------------------- 4. Test
    if ($SkipTests) {
        Warn '已略過測試 (-SkipTests)'
    }
    else {
        Step 'cargo test --release (黃金資料比對，約 20 MB，可能需要一會兒)'
        Run 'cargo' @('test', '--release', '--manifest-path', $Manifest)
        Ok '測試通過'
    }

    if ($Bench) {
        Step '效能量測'
        Run 'cargo' @('run', '--release', '--example', 'bench', '--manifest-path', $Manifest)
    }

    # ---------------------------------------------------------------- 5. ABI 驗證
    Step '驗證 DLL 的 ABI 與 C# 端常數一致'
    Test-NativeAbi (Split-Path $DllPath -Parent)

    # ---------------------------------------------------------------- 6. Publish
    if ($Publish) {
        Step 'dotnet publish (win-x64)'
        if (-not (Has 'dotnet')) {
            throw '找不到 dotnet。請先安裝 .NET SDK (本專案目標為 net11.0)：winget install Microsoft.DotNet.SDK.10 (或對應的 11.x SDK)'
        }
        $outName = if ($Release) { 'publish\release' } else { 'publish\windows' }
        $out = Join-Path $Root $outName
        if ($Release -and (Test-Path $out)) {
            # 發布版每次從乾淨資料夾開始，避免殘留舊檔
            Remove-Item $out -Recurse -Force
        }

        # 共用的 dotnet 參數
        $dn = @('--configuration', 'Release', '-r', 'win-x64', '--output', $out, '-p:Optimize=true')
        if ($Release) {
            # 不產生 .pdb 除錯符號 (發布版不需要，也更小)
            $dn += @('-p:DebugType=none', '-p:DebugSymbols=false')
        }
        if ($Quiet) {
            # 只顯示錯誤，不印數百行警告
            $dn += @('-nologo', '-v:q', '-clp:ErrorsOnly')
        }

        Push-Location $Root
        try {
            $rs = @('restore'); if ($Quiet) { $rs += @('-nologo', '-v:q') }
            Run 'dotnet' $rs
            Run 'dotnet' (@('publish', 'VRCFaceTracking\VRCFaceTracking.csproj') + $dn)
            Run 'dotnet' (@('publish', 'VRCFaceTracking.ModuleProcess\VRCFaceTracking.ModuleProcess.csproj') + $dn)
        }
        finally { Pop-Location }

        # csproj 會自動複製；若沒有就手動補上
        $dest = Join-Path $out 'vrcft_mutation.dll'
        if (-not (Test-Path $dest)) {
            Copy-Item $DllPath $dest -Force
            Warn 'csproj 未自動複製，已手動補上 DLL'
        }
        Ok "發佈完成：$out"

        Step '驗證「發佈資料夾裡」的 DLL'
        Test-NativeAbi $out
    }

    # ---------------------------------------------------------------- 總結
    Write-Host "`n完成。" -ForegroundColor Green
    Write-Host "DLL：$DllPath"
    if (-not $Publish) {
        Write-Host '下一步：把 DLL 放到 VRCFaceTracking.exe 同一資料夾，或加上 -Publish 重跑。'
    }
    Write-Host '執行後請開啟程式的「輸出」頁，若出現以下任一句代表退回託管版：'
    Write-Host '  - 原生變異模組 (...) 回報錯誤，改用託管程式碼。'
    Write-Host '  - 原生直輸引擎無法啟動（代碼 ...），改用託管版本'
    Write-Host '並確認沒有設定環境變數 VRCFT_DISABLE_NATIVE=1。'
    if ($Release) { Write-Host "發布版位置：$(Join-Path $Root 'publish\release')" }
}
catch {
    Write-Host "`n[失敗] $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
