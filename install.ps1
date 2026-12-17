# タスクリスト（アプリ）と task-loop スキルをこの PC に入れる。
# 使い方: このフォルダで  powershell -ExecutionPolicy Bypass -File install.ps1
# 何度実行してもよい。設定ファイル（repos.json・taskboard.json）とタスクのデータは上書きしない。
# 旧版（task-orchestrator スキル・起動プロンプト.txt）は消さない（切り戻し用に残す）。
param([string]$UserName)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$utf8 = New-Object Text.UTF8Encoding($false)
$docs = [Environment]::GetFolderPath('MyDocuments')
$work = Join-Path $docs 'task-orchestrator'   # 既存設定と切り戻しのため旧名のまま
$skill = Join-Path $env:USERPROFILE '.claude\skills\task-loop'
$oldSkill = Join-Path $env:USERPROFILE '.claude\skills\task-orchestrator'
$bin = Join-Path $env:USERPROFILE '.local\bin'
$exe = Join-Path $work 'app\TaskBoard.exe'

# 0. 先に確かめる（ここで止まれば何も変えていない）
if (-not (Test-Path (Join-Path $here 'app\TaskBoard.exe'))) {
    throw 'app\TaskBoard.exe がありません。README の手順で source をビルドし、このフォルダに app フォルダを作って、その中に TaskBoard.exe を置いてから実行してください。'
}
if (Get-Process TaskBoard -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'タスクリストが動いています。閉じてからもう一度実行してください。'
}

# 1. スキル（repos.json は既存を残す。無ければ旧スキルの repos.json を引き継ぐ）
$repos = Join-Path $skill 'repos.json'
$keepRepos = Test-Path $repos
New-Item -ItemType Directory -Force $skill | Out-Null
Copy-Item (Join-Path $here 'skill\task-loop\*') $skill -Recurse -Force
$newRepos = $false
if ($keepRepos) {
    # 既存の repos.json はそのまま（配布物に repos.json は含まれない）
} elseif (Test-Path (Join-Path $oldSkill 'repos.json')) {
    Copy-Item (Join-Path $oldSkill 'repos.json') $repos
    Write-Host "旧スキルの repos.json を引き継ぎました: $repos"
} else {
    Copy-Item (Join-Path $skill 'repos.example.json') $repos
    $newRepos = $true
}

# 2. 短い名前のコマンド（tf / msbuild4。既にあるものは上書きしない）
New-Item -ItemType Directory -Force $bin | Out-Null
foreach ($c in Get-ChildItem (Join-Path $here 'bin') -Filter *.cmd) {
    $d = Join-Path $bin $c.Name
    if (-not (Test-Path $d)) { Copy-Item $c.FullName $d } else { Write-Host "$($c.Name) は既にあるので上書きしません" }
}

# 3. アプリ（起動プロンプトは廃止。ループ指示はアプリが生成する）
New-Item -ItemType Directory -Force (Join-Path $work 'app'), (Join-Path $work 'logs') | Out-Null
Copy-Item (Join-Path $here 'app\TaskBoard.exe') $exe -Force
$cfg = Join-Path $work 'taskboard.json'
if (-not (Test-Path $cfg)) {
    if (-not $UserName) { $UserName = Read-Host '画面と履歴に出すあなたの呼び名（例: 高橋さん）' }
    if (-not $UserName) { $UserName = 'あなた' }
    [IO.File]::WriteAllText($cfg, "{`r`n  ""user_name"": ""$($UserName.Replace('"', ''))""`r`n}`r`n", $utf8)
}

# 4. デスクトップのアイコン
$ws = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) 'タスクリスト.lnk'))
$lnk.TargetPath = $exe
$lnk.WorkingDirectory = Split-Path $exe
$lnk.Save()

# 5. このあとの作業
Write-Host ''
Write-Host '入れました。'
if (-not (Test-Path (Join-Path $bin 'claude.exe'))) { Write-Warning "Claude Code（$bin\claude.exe）が見つかりません。先に Claude Code を入れてください。" }
Write-Host ''
Write-Host 'このあと、ご自身でやること:'
$n = 1
if ($newRepos) { Write-Host "  $n. $repos を開き、自分のリポジトリの場所・ビルド方法に書き換える（例のまま動きません）"; $n++ }
Write-Host "  $n. Claude Code にログインする:  claude auth login"; $n++
Write-Host "  $n. 無人で動かすための許可を ~\.claude\settings.json の permissions.allow に追記する（雛形: $skill\settings-permissions.json）"; $n++
Write-Host "  $n. デスクトップの「タスクリスト」から起動する"
