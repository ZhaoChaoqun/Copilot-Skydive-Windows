<#
.SYNOPSIS
Manually downloads and SHA-256 verifies the canonical single-file CAM++ v2 ONNX speaker embedding model
(FunASR / 3D-Speaker speech_campplus_sv_zh-cn_16k-common) for Windows local speaker verification.

.DESCRIPTION
Aligned with macOS scripts/fetch_speaker_embedding_model.sh:
  - Skydive NEVER downloads models automatically at startup.
  - Run this script explicitly to install the verified ~27 MB ONNX model into:
      %LocalAppData%\CopilotSkydive\models\3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx
  - Uses Windows 11 inbox C:\Windows\System32\onnxruntime.dll (CPU-only, zero extra runtime needed).
  - Verifies mandatory SHA-256 digest before atomically moving into place.

.EXAMPLE
powershell -ExecutionPolicy Bypass -File scripts\fetch-speaker-embedding-model.ps1
#>
[CmdletBinding()]
param(
    [string]$ModelsDir = '',
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ModelFileName = '3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx'
$ExpectedSha256 = 'e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25'
$DownloadUrl = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx'

if ([string]::IsNullOrWhiteSpace($ModelsDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR)) {
        $ModelsDir = $env:SKYDIVE_SPEAKER_EMBEDDING_MODELS_DIR
    } else {
        $ModelsDir = Join-Path $env:LOCALAPPDATA 'CopilotSkydive\models'
    }
}

if (-not [System.IO.Path]::IsPathRooted($ModelsDir)) {
    throw "ModelsDir must be an absolute path: $ModelsDir"
}

$targetDir = [System.IO.Path]::GetFullPath($ModelsDir)
$targetPath = Join-Path $targetDir $ModelFileName

if (-not $Force -and (Test-Path -LiteralPath $targetPath -PathType Leaf)) {
    $existingHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $targetPath).Hash.ToLowerInvariant()
    if ($existingHash -eq $ExpectedSha256) {
        Write-Host "CAM++ v2 ONNX model already installed and verified: $targetPath"
        exit 0
    }
    Write-Warning "Existing model digest mismatch ($existingHash); re-downloading..."
}

New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
$tempPath = Join-Path $targetDir ("$ModelFileName." + [Guid]::NewGuid().ToString('N') + '.tmp')

try {
    Write-Host "Downloading $ModelFileName (~27 MB) from official sherpa-onnx release..."
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $tempPath -UseBasicParsing

    $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $tempPath).Hash.ToLowerInvariant()
    if ($actualHash -ne $ExpectedSha256) {
        throw "SHA-256 verification failed! Expected $ExpectedSha256, got $actualHash"
    }

    # Compatible with both Windows PowerShell 5.1 (.NET Framework) and PowerShell 7+
    # Use [NullString]::Value so PS 5.1 passes true CLR null rather than "" for backupFileName.
    if (Test-Path -LiteralPath $targetPath -PathType Leaf) {
        [System.IO.File]::Replace($tempPath, $targetPath, [NullString]::Value)
    } else {
        [System.IO.File]::Move($tempPath, $targetPath)
    }
    Write-Host "Installed and verified CAM++ v2 ONNX model:"
    Write-Host "  Path:   $targetPath"
    Write-Host "  SHA256: $actualHash"
    Write-Host "Restart Copilot Skydive to activate local on-device speaker verification."
}
catch {
    if (Test-Path -LiteralPath $tempPath) {
        Remove-Item -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue
    }
    throw
}
