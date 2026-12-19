# PenGimmick 入力ツールの自動起動を設定・解除する
#  設定: ツール本体を %LOCALAPPDATA%\PenGimmick にコピーし、スタートアップ（ログオン時に起動）に登録して、今すぐ起動する。
#        ログオン後はタスクトレイで VRChat の起動を待ち、VRChat を起動すると入力を読み始める（-Stay）。
#        コピーを使うのは、アバターのプロジェクトを移動・削除しても自動起動が壊れないようにするため。
#        ツールを更新したときは、もう一度設定する（コピーが新しくなる）。
#  解除: スタートアップから外し、動いているツールを止め、コピーを消す。
# 使い方: 自動起動を設定.bat / 自動起動を設定_左手.bat / 自動起動を解除.bat をダブルクリック。
param(
    [switch]$Left,
    [switch]$Remove,
    [string]$TestRoot  # 動作確認用: スタートアップとコピー先をこのフォルダーの中にし、ツールの停止・起動もしない
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

$name = 'PenGimmick 入力ツール'
if ($TestRoot) {
    $startup = Join-Path $TestRoot 'Startup'
    $dir = Join-Path $TestRoot 'PenGimmick'
    New-Item -ItemType Directory -Force $startup | Out-Null
} else {
    $startup = [Environment]::GetFolderPath('Startup')
    $dir = Join-Path $env:LOCALAPPDATA 'PenGimmick'
}
$lnk = Join-Path $startup "$name.lnk"
$installed = Join-Path $dir 'PenInput.ps1'
$conhost = Join-Path $env:WINDIR 'System32\conhost.exe'

function Show-Message([string]$text, [string]$icon = 'Information') {
    if ($TestRoot) { Write-Output $text; return }
    [System.Windows.Forms.MessageBox]::Show($text, $name, 'OK', $icon) | Out-Null
}

# OSC で値を 1 つ送る（止めたツールが描く・取り消すを押したまま終わっていても、アバター側を離した状態に戻す）
function Send-Osc([string]$address, $value, [int]$port = 9000) {
    function Pad([byte[]]$b) { $n = [Math]::Floor($b.Length / 4 + 1) * 4; $r = New-Object byte[] $n; [Array]::Copy($b, $r, $b.Length); return ,$r }
    $a = Pad ([Text.Encoding]::ASCII.GetBytes($address))
    if ($value -is [bool]) { $t = Pad ([Text.Encoding]::ASCII.GetBytes($(if ($value) { ',T' } else { ',F' }))); $v = @() }
    else { $t = Pad ([Text.Encoding]::ASCII.GetBytes(',f')); $v = [BitConverter]::GetBytes([single]$value); [Array]::Reverse($v) }
    $msg = [byte[]]($a + $t + $v)
    $udp = New-Object Net.Sockets.UdpClient
    try { [void]$udp.Send($msg, $msg.Length, '127.0.0.1', $port) } finally { $udp.Close() }
}

# 動いている入力ツールを止める（手で開いたものも含む。2 つ同時には動かせないため）
function Stop-PenInput {
    if ($TestRoot) { return 0 }
    $procs = @(Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like '*PenInput.ps1*' })
    foreach ($p in $procs) { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue }
    if ($procs.Count -gt 0) {
        Start-Sleep -Milliseconds 300
        Send-Osc '/avatar/parameters/Pen/Draw' $false
        Send-Osc '/avatar/parameters/Pen/Undo' $false
        Send-Osc '/avatar/parameters/Pen/Pressure' 1.0
        Send-Osc '/avatar/parameters/Pen/ToolOn' $false
    }
    return $procs.Count
}

try {
    if ($Remove) {
        $had = Test-Path $lnk
        if ($had) { Remove-Item $lnk -Force }
        $stopped = Stop-PenInput
        if (Test-Path $installed) { Remove-Item $installed -Force }
        $text = if ($had) { "自動起動を解除しました。次からは Windows にログオンしても入力ツールは起動しません。" }
                else { "自動起動は設定されていませんでした。" }
        if ($stopped -gt 0) { $text += "`n`n動いていた入力ツールも止めました。" }
        Show-Message $text
        return
    }

    $source = Join-Path $PSScriptRoot 'PenInput.ps1'
    if (-not (Test-Path $source)) { throw "PenInput.ps1 が見つかりません: $source" }
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item $source $installed -Force

    $toolArgs = "--headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$installed`" -Tray -Stay"
    if ($Left) { $toolArgs += ' -Left' }
    $shell = New-Object -ComObject WScript.Shell
    $s = $shell.CreateShortcut($lnk)
    $s.TargetPath = $conhost
    $s.Arguments = $toolArgs
    $s.WorkingDirectory = $dir
    $s.WindowStyle = 7  # 最小化（conhost --headless なので画面には出ない）
    $s.Description = 'PenGimmick 入力ツール（VRChat のペンギミック用。VRChat の起動を待って入力を送る）'
    $s.Save()

    # 手で開いたものや前の設定のものを止めて、新しい設定で起動し直す
    $stopped = Stop-PenInput
    if (-not $TestRoot) { Start-Process -FilePath $conhost -ArgumentList $toolArgs -WorkingDirectory $dir }

    $hand = if ($Left) { '左手' } else { '右手' }
    Show-Message ("自動起動を設定しました（${hand}で持つ版）。`n`n" +
        "Windows にログオンするとタスクトレイ（画面右下）で待機し、VRChat を起動すると入力を読み始めます。" +
        "今も起動しました（ペンのアイコン）。`n`n" +
        "入力ツールを更新したときは、もう一度この設定をしてください。やめるときは「自動起動を解除.bat」。")
}
catch {
    Show-Message ("自動起動の設定に失敗しました。`n`n" + $_) 'Error'
    exit 1
}
