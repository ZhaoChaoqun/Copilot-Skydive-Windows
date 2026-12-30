<#
.SYNOPSIS
Builds self-contained Windows tester ZIP bundles (ARM64 / x64) with a pre-bundled sidecar `.env`
so testers can unzip and run `Skydive.Windows.exe` directly without configuring ASR/LLM endpoints or keys.

.DESCRIPTION
SECURITY:
- Never commit `.env` files or API keys to git. Output always writes strictly under gitignored `dist\tester-packages\`.
- Always use a dedicated, budget-capped, revocable testing API key for client-distributed tester bundles.
- Prefer passing keys via a local `.env` file (`-EnvFile`) or environment variables
  (`$env:SKYDIVE_BUNDLE_API_KEY`, `$env:SKYDIVE_BUNDLE_TRANSCRIPTION_API_KEY`) rather than CLI arguments
  so secrets do not remain in PowerShell command history.

.EXAMPLE
# Recommended: build zero-login tester zips from a local secret `.env` (outside git)
powershell -ExecutionPolicy Bypass -File scripts\package-tester-bundle.ps1 -EnvFile "C:\temp\skydive-tester.env"

.EXAMPLE
# Or inject key via env var using your existing %LocalAppData%\CopilotSkydive\.env endpoint
$env:SKYDIVE_BUNDLE_API_KEY = "<your-revocable-test-key>"
powershell -ExecutionPolicy Bypass -File scripts\package-tester-bundle.ps1
Remove-Item Env:SKYDIVE_BUNDLE_API_KEY

.EXAMPLE
# Build Entra-only bundle (no API key embedded; testers must have `az login` + RBAC)
powershell -ExecutionPolicy Bypass -File scripts\package-tester-bundle.ps1 -AllowEntraOnly
#>
[CmdletBinding()]
param(
    [string]$EnvFile = '',
    [string]$Endpoint = '',
    [string]$TenantId = '',
    [string]$ApiKey = '',
    [string]$TranscriptionUrl = '',
    [string]$TranscriptionApiKey = '',
    [string]$TerraModel = '',
    [string]$TranscriptionModel = '',
    [string[]]$Runtimes = @('win-arm64', 'win-x64'),
    [string]$DotnetPath = '',
    [switch]$ReusePublished,
    [Alias('AllowEntraOnly')]
    [switch]$EntraSso
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projPath = Join-Path $repoRoot 'src\Skydive.Windows\Skydive.Windows.csproj'
if (-not (Test-Path $projPath)) {
    throw "Project file not found: $projPath"
}

[xml]$csprojXml = Get-Content -Path $projPath -Raw -Encoding UTF8
$version = [string]$csprojXml.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    $version = '0.0.0'
}
$version = $version.Trim()

function Test-HasDotnetSdk([string]$exe) {
    if ([string]::IsNullOrWhiteSpace($exe) -or -not (Test-Path $exe)) { return $false }
    try {
        $sdks = & $exe --list-sdks 2>$null
        return ($LASTEXITCODE -eq 0) -and ($null -ne $sdks) -and (@($sdks | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }).Count -gt 0)
    } catch {
        return $false
    }
}

function Resolve-DotnetExe([string]$explicitPath) {
    if (-not [string]::IsNullOrWhiteSpace($explicitPath)) {
        if (-not (Test-Path $explicitPath)) { throw "Specified dotnet.exe not found: $explicitPath" }
        return (Resolve-Path $explicitPath).Path
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and (Test-HasDotnetSdk $cmd.Source)) { return $cmd.Source }

    $tempSdkRoot = Join-Path $env:LOCALAPPDATA 'Temp'
    if (Test-Path $tempSdkRoot) {
        $candidate = Get-ChildItem -Path $tempSdkRoot -Directory -Filter 'skydive-dotnet-sdk-*' -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'dotnet.exe' } |
            Where-Object { Test-HasDotnetSdk $_ } |
            Select-Object -First 1
        if ($candidate) { return $candidate }
    }
    throw "No .NET SDK found on PATH or in %LOCALAPPDATA%\Temp\skydive-dotnet-sdk-* (pass -DotnetPath <path-to-sdk-dotnet.exe>)."
}

function Parse-DotEnvFile([string]$path) {
    $map = [ordered]@{}
    if ([string]::IsNullOrWhiteSpace($path) -or -not (Test-Path $path)) {
        return $map
    }
    foreach ($rawLine in (Get-Content -Path $path -Encoding UTF8)) {
        $line = $rawLine.Trim()
        if ($line.Length -eq 0 -or $line.StartsWith('#')) { continue }
        if ($line.StartsWith('export ')) { $line = $line.Substring(7).Trim() }
        $eq = $line.IndexOf('=')
        if ($eq -le 0) { continue }
        $k = $line.Substring(0, $eq).Trim().TrimStart([char]0xFEFF)
        $v = $line.Substring($eq + 1).Trim()
        if ($v.Length -ge 2 -and (($v.StartsWith('"') -and $v.EndsWith('"')) -or ($v.StartsWith("'") -and $v.EndsWith("'")))) {
            $v = $v.Substring(1, $v.Length - 2)
        }
        if (-not [string]::IsNullOrWhiteSpace($k)) {
            $map[$k] = $v
        }
    }
    return $map
}

function Format-DotEnvLine([string]$key, [string]$value) {
    if ($value -match '[\s#"'']') {
        $escaped = $value.Replace('\', '\\').Replace('"', '\"')
        return "$key=`"$escaped`""
    }
    return "$key=$value"
}

$sourceEnvFile = $EnvFile
if ([string]::IsNullOrWhiteSpace($sourceEnvFile)) {
    $defaultLocalEnv = Join-Path $env:LOCALAPPDATA 'CopilotSkydive\.env'
    if (Test-Path $defaultLocalEnv) {
        $sourceEnvFile = $defaultLocalEnv
    }
} elseif (-not (Test-Path $sourceEnvFile)) {
    throw "Specified -EnvFile does not exist: $sourceEnvFile"
}

$config = Parse-DotEnvFile $sourceEnvFile

function Normalize-AzureResourceKey([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $t = $raw.Trim()
    if ($t.Contains('\')) { return $null }
    if ($t -notmatch '://') { $t = "https://$t" }
    try { $u = [Uri]$t } catch { return $null }
    if ([string]::IsNullOrWhiteSpace($u.Host) -or $u.UserInfo.Length -gt 0) { return $null }
    $scheme = $u.Scheme.ToLowerInvariant()
    if ($scheme -eq 'wss') { $scheme = 'https' } elseif ($scheme -eq 'ws') { $scheme = 'http' }
    $h = $u.IdnHost.ToLowerInvariant()
    $portPart = if (($scheme -eq 'https' -and $u.Port -eq 443) -or ($scheme -eq 'http' -and $u.Port -eq 80)) { '' } else { ":$($u.Port)" }
    foreach ($suf in @('.cognitiveservices.azure.com', '.services.ai.azure.com', '.openai.azure.com')) {
        if ($h.EndsWith($suf)) {
            $prefix = $h.Substring(0, $h.Length - $suf.Length)
            if ($prefix.Length -eq 0 -or $prefix.Contains('.') -or $prefix -eq 'your-resource') { return $null }
            $h = "$prefix.openai.azure.com"
            return "${scheme}://${h}${portPart}"
        }
    }
    return "${scheme}://${h}${portPart}$($u.AbsolutePath.TrimEnd('/').ToLowerInvariant())"
}

function Get-EffectivePrimaryEndpoint($cfg) {
    foreach ($alias in @('SKYDIVE_RESPONSES_ENDPOINT', 'AZURE_OPENAI_ENDPOINT', 'AZURE_OPENAI_BASE_URL')) {
        if ($cfg.Contains($alias) -and -not [string]::IsNullOrWhiteSpace([string]$cfg[$alias])) {
            return ([string]$cfg[$alias]).Trim()
        }
    }
    return $null
}

$primaryRawBefore = Get-EffectivePrimaryEndpoint $config
$primaryBefore = Normalize-AzureResourceKey $primaryRawBefore
$sttBefore = Normalize-AzureResourceKey $(if (-not [string]::IsNullOrWhiteSpace([string]$config['SKYDIVE_TRANSCRIPTION_URL'])) { [string]$config['SKYDIVE_TRANSCRIPTION_URL'] } else { $primaryRawBefore })
$decisionBefore = Normalize-AzureResourceKey $(if (-not [string]::IsNullOrWhiteSpace([string]$config['SKYDIVE_DECISION_ENDPOINT'])) { [string]$config['SKYDIVE_DECISION_ENDPOINT'] } else { $primaryRawBefore })

# Apply optional env-var / parameter overrides (never echoing secrets) and track explicit key/endpoint overrides
$overridePrimaryEndpoint = $false
$overridePrimaryKey = $false
$overrideSttKey = $false
if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_BUNDLE_ENDPOINT)) { $config['AZURE_OPENAI_ENDPOINT'] = $env:SKYDIVE_BUNDLE_ENDPOINT.Trim(); $overridePrimaryEndpoint = $true }
if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_BUNDLE_TENANT_ID)) { $config['SKYDIVE_AZURE_TENANT_ID'] = $env:SKYDIVE_BUNDLE_TENANT_ID.Trim() }
if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_BUNDLE_API_KEY)) { $config['AZURE_OPENAI_API_KEY'] = $env:SKYDIVE_BUNDLE_API_KEY.Trim(); $overridePrimaryKey = $true }
if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_BUNDLE_TRANSCRIPTION_URL)) { $config['SKYDIVE_TRANSCRIPTION_URL'] = $env:SKYDIVE_BUNDLE_TRANSCRIPTION_URL.Trim() }
if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_BUNDLE_TRANSCRIPTION_API_KEY)) { $config['SKYDIVE_TRANSCRIPTION_API_KEY'] = $env:SKYDIVE_BUNDLE_TRANSCRIPTION_API_KEY.Trim(); $overrideSttKey = $true }
if (-not [string]::IsNullOrWhiteSpace($Endpoint)) { $config['AZURE_OPENAI_ENDPOINT'] = $Endpoint.Trim(); $overridePrimaryEndpoint = $true }
if (-not [string]::IsNullOrWhiteSpace($TenantId)) { $config['SKYDIVE_AZURE_TENANT_ID'] = $TenantId.Trim() }
if (-not [string]::IsNullOrWhiteSpace($ApiKey)) { $config['AZURE_OPENAI_API_KEY'] = $ApiKey.Trim(); $overridePrimaryKey = $true }
if (-not [string]::IsNullOrWhiteSpace($TranscriptionUrl)) { $config['SKYDIVE_TRANSCRIPTION_URL'] = $TranscriptionUrl.Trim() }
if (-not [string]::IsNullOrWhiteSpace($TranscriptionApiKey)) { $config['SKYDIVE_TRANSCRIPTION_API_KEY'] = $TranscriptionApiKey.Trim(); $overrideSttKey = $true }
if (-not [string]::IsNullOrWhiteSpace($TerraModel)) { $config['SKYDIVE_TERRA_MODEL'] = $TerraModel.Trim() }
if (-not [string]::IsNullOrWhiteSpace($TranscriptionModel)) { $config['SKYDIVE_TRANSCRIPTION_MODEL'] = $TranscriptionModel.Trim() }

if ($overridePrimaryEndpoint) {
    # Clear stale lower-priority primary aliases so explicit -Endpoint / SKYDIVE_BUNDLE_ENDPOINT always wins.
    $config.Remove('SKYDIVE_RESPONSES_ENDPOINT')
    $config.Remove('AZURE_OPENAI_BASE_URL')
}

# Paired-credential anti-splicing at packaging time: never flatten a lower-layer key onto an overridden resource!
$primaryRawAfter = Get-EffectivePrimaryEndpoint $config
$primaryAfter = Normalize-AzureResourceKey $primaryRawAfter
$sttAfter = Normalize-AzureResourceKey $(if (-not [string]::IsNullOrWhiteSpace([string]$config['SKYDIVE_TRANSCRIPTION_URL'])) { [string]$config['SKYDIVE_TRANSCRIPTION_URL'] } else { $primaryRawAfter })
$decisionAfter = Normalize-AzureResourceKey $(if (-not [string]::IsNullOrWhiteSpace([string]$config['SKYDIVE_DECISION_ENDPOINT'])) { [string]$config['SKYDIVE_DECISION_ENDPOINT'] } else { $primaryRawAfter })

if ($primaryBefore -ne $primaryAfter -and -not $overridePrimaryKey) { $config.Remove('AZURE_OPENAI_API_KEY') }
if ($sttBefore -ne $sttAfter -and -not $overrideSttKey) { $config.Remove('SKYDIVE_TRANSCRIPTION_API_KEY') }
if ($decisionBefore -ne $decisionAfter) { $config.Remove('SKYDIVE_DECISION_API_KEY') }

if ($EntraSso) {
    $config.Remove('AZURE_OPENAI_API_KEY')
    $config.Remove('SKYDIVE_TRANSCRIPTION_API_KEY')
    $config.Remove('SKYDIVE_DECISION_API_KEY')
}

$hasEndpoint = -not [string]::IsNullOrWhiteSpace($primaryRawAfter)
$hasApiKey = $config.Contains('AZURE_OPENAI_API_KEY') -and -not [string]::IsNullOrWhiteSpace($config['AZURE_OPENAI_API_KEY'])
$hasSttKey = $config.Contains('SKYDIVE_TRANSCRIPTION_API_KEY') -and -not [string]::IsNullOrWhiteSpace($config['SKYDIVE_TRANSCRIPTION_API_KEY'])

if (-not $hasEndpoint) {
    throw "Missing AZURE_OPENAI_ENDPOINT. Supply -EnvFile <path> or -Endpoint <https://your-resource.cognitiveservices.azure.com>."
}

if (-not $hasApiKey -and -not $EntraSso) {
    throw @"
Missing AZURE_OPENAI_API_KEY for key-bundled tester package!
  - For Microsoft Entra ID browser SSO (recommended, zero API keys, no Azure CLI needed):
    powershell -ExecutionPolicy Bypass -File scripts\package-tester-bundle.ps1 -EntraSso -TenantId <tenant-guid>
  - For zero-login key-bundled package (dedicated revocable test key only):
    `$env:SKYDIVE_BUNDLE_API_KEY = "<revocable-test-key>"; powershell -ExecutionPolicy Bypass -File scripts\package-tester-bundle.ps1
"@
}

$dotnet = Resolve-DotnetExe $DotnetPath
$outRoot = Join-Path $repoRoot 'dist\tester-packages'
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null

# Ensure UTF-8 without BOM for `.env` and README
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
Add-Type -AssemblyName System.IO.Compression.FileSystem

$envLines = New-Object System.Collections.Generic.List[string]
$envLines.Add("# Copilot Skydive Windows v$version — Preconfigured Tester Bundle")
$envLines.Add("# Do NOT share this file publicly or commit it to git.")
foreach ($k in $config.Keys) {
    $val = [string]$config[$k]
    if (-not [string]::IsNullOrWhiteSpace($val)) {
        $envLines.Add((Format-DotEnvLine $k $val))
    }
}
$dotEnvContent = ($envLines -join "`r`n") + "`r`n"

$authModeNote = if ($hasApiKey) {
    "本体验包已内置专用测试配置（同目录 .env），无需安装 .NET、无需安装 Azure CLI、无需登录或填写任何 Endpoint/Key。"
} else {
    "本体验包已预置 Endpoint（零密钥分发），无需安装 .NET、无需安装 Azure CLI、无需手填任何 Endpoint/Key。首次语音/文本对话（或右键系统托盘图标点击「登录 / 切换微软账号」）会自动在浏览器弹出微软工作账号登录，登录一次后即自动加密缓存免重复登录。"
}

$readmeContent = @"
Copilot Skydive for Windows v$version — 体验与测试指南
==================================================

1. 启动方式
   - 请先将整个压缩包【完整解压】到任意本地文件夹（不要直接在压缩包内双击运行）。
   - 确保 Skydive.Windows.exe 与同目录下的 .env 文件在同一文件夹中。
   - 双击 Skydive.Windows.exe 即可启动（独立自包含程序，无需安装 .NET 运行时）。

2. 认证与配置说明
   - $authModeNote
   - 注意：请勿公开转发本压缩包或 .env 文件。

3. 常用快捷键
   - Ctrl + Alt + Space : 开始 / 停止实时语音控制（或直接点击屏幕顶部光球/胶囊）
   - Ctrl + Alt + K     : 打开文本指令输入框
   - Ctrl + Alt + Esc   : 紧急停止当前动作（冲突时自动回退 Ctrl + Alt + Backspace）
   - 物理晃动鼠标或点击 : 随时抢回鼠标控制权并中断 Agent

4. 常见问题
   - 首次启动如弹出 Windows SmartScreen 提示，点击「更多信息」 -> 「仍要运行」。
   - 如需反馈问题，可右键系统托盘 Skydive 图标 -> 「打开日志与回放目录」，把最新的 replay-*.html 和 events-*.jsonl 发给开发同学即可。
"@

$modeLabel = if ($hasApiKey) { 'key-bundled' } else { 'entra-browser-sso' }
Write-Output "Packaging Copilot Skydive v$version ($modeLabel) from env source: $(if ($sourceEnvFile) { $sourceEnvFile } else { '<overrides>' })"
Write-Output "Configured keys: [$($config.Keys -join ', ')] (Endpoint=$hasEndpoint, ApiKey=$hasApiKey, DedicatedSttKey=$hasSttKey)"

foreach ($rid in $Runtimes) {
    $existingPubDir = Join-Path $repoRoot "dist\publish-v$version-$rid"
    $existingExe = Join-Path $existingPubDir 'Skydive.Windows.exe'
    $isolatedPubDir = Join-Path $outRoot "_publish-$rid"
    $exeSrc = $existingExe

    if (-not $ReusePublished -or -not (Test-Path $existingExe)) {
        if (Test-Path $isolatedPubDir) { Remove-Item -Recurse -Force $isolatedPubDir }
        Write-Output "Publishing self-contained single-file binary for $rid..."
        & $dotnet publish $projPath -c Release -r $rid --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $isolatedPubDir -v minimal
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed for $rid with exit code $LASTEXITCODE"
        }
        $exeSrc = Join-Path $isolatedPubDir 'Skydive.Windows.exe'
    }

    $stageName = "Skydive-Windows-v$version-tester-$rid"
    $stageDir = Join-Path $outRoot $stageName
    $zipPath = Join-Path $outRoot "$stageName.zip"

    if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    Copy-Item -Path $exeSrc -Destination (Join-Path $stageDir 'Skydive.Windows.exe') -Force
    [System.IO.File]::WriteAllText((Join-Path $stageDir '.env'), $dotEnvContent, $utf8NoBom)
    [System.IO.File]::WriteAllText((Join-Path $stageDir 'README-体验指南.txt'), $readmeContent, $utf8NoBom)
    $scriptsOutDir = Join-Path $stageDir 'scripts'
    New-Item -ItemType Directory -Force -Path $scriptsOutDir | Out-Null
    Copy-Item -Path (Join-Path $repoRoot 'scripts\start-local-gemma-decision.ps1') -Destination (Join-Path $scriptsOutDir 'start-local-gemma-decision.ps1') -Force
    Copy-Item -Path (Join-Path $repoRoot 'scripts\fetch-speaker-embedding-model.ps1') -Destination (Join-Path $scriptsOutDir 'fetch-speaker-embedding-model.ps1') -Force

    # Use ZipFile.CreateFromDirectory directly so dotfiles (`.env`) are ALWAYS preserved cleanly.
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageDir,
        $zipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true)

    # Verify archive contents deterministically
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entryNames = @($zip.Entries | ForEach-Object { $_.FullName })
    } finally {
        $zip.Dispose()
    }
    $normEntries = @($entryNames | ForEach-Object { $_ -replace '\\', '/' })
    $hasExe = @($normEntries | Where-Object { $_ -like '*/Skydive.Windows.exe' }).Count -eq 1
    $hasDotEnv = @($normEntries | Where-Object { $_ -like '*/.env' }).Count -eq 1
    $hasReadme = @($normEntries | Where-Object { $_ -like '*/README-体验指南.txt' }).Count -eq 1
    if (-not ($hasExe -and $hasDotEnv -and $hasReadme)) {
        throw "Archive verification failed for $zipPath; entries=[$($entryNames -join ', ')]"
    }

    # Remove unpacked staging directory and isolated publish cache so no extra plaintext `.env` lingers outside the zip
    Remove-Item -Recurse -Force $stageDir
    if (Test-Path $isolatedPubDir) { Remove-Item -Recurse -Force $isolatedPubDir }

    $sizeMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Output "CREATED: $zipPath (${sizeMb} MB) [entries: $($entryNames -join ', ')]"
}
