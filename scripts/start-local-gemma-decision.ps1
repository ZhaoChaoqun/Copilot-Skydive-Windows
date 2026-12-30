<#
.SYNOPSIS
Launches an external loopback-only llama-server instance serving a local Gemma GGUF model
for Skydive Windows single-track 5-class semantic voice routing (wait/chat/run/change/stop;
SKYDIVE_DECISION_BACKEND=local).

.DESCRIPTION
Aligned 1:1 with macOS Skydive LlamaGemmaDecisionSidecar flags:
  --host 127.0.0.1 --port <Port> --offline -np 2 -c <ContextSize>
  --cache-prompt --swa-full --reasoning off --no-webui

Skydive itself never downloads models, never spawns llama-server automatically, and never
silently falls back to cloud routing when loopback inference is unavailable.
Run this helper manually in a foreground terminal (Ctrl+C to stop), then set:
  SKYDIVE_DECISION_BACKEND=local
  SKYDIVE_DECISION_LOCAL_URL=http://127.0.0.1:<Port>
  SKYDIVE_CLOUD_DECISION_MODE=shadow   # shadow/off use 0ms deterministic fallback; set active to opt into 5-class semantic routing

.EXAMPLE
powershell -ExecutionPolicy Bypass -File scripts\start-local-gemma-decision.ps1 `
    -LlamaServerPath "C:\tools\llama\llama-server.exe" `
    -ModelPath "C:\models\gemma-4-E2B-it-Q4_K_M.gguf" `
    -Port 8088
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$LlamaServerPath,

    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$ModelPath,

    [ValidateRange(1, 65535)]
    [int]$Port = 8088,

    [ValidateRange(512, 65536)]
    [int]$ContextSize = 4096,

    [ValidateRange(0, 999)]
    [int]$GpuLayers = 99
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $LlamaServerPath -PathType Leaf)) {
    throw "llama-server executable not found: $LlamaServerPath"
}
if (-not (Test-Path -LiteralPath $ModelPath -PathType Leaf)) {
    throw "GGUF model file not found: $ModelPath"
}

$resolvedServer = (Resolve-Path -LiteralPath $LlamaServerPath).Path
$resolvedModel = (Resolve-Path -LiteralPath $ModelPath).Path

$argsList = @(
    '-m', $resolvedModel,
    '--host', '127.0.0.1',
    '--port', $Port.ToString(),
    '--offline',
    '-np', '2',
    '-c', $ContextSize.ToString(),
    '-ngl', $GpuLayers.ToString(),
    '--cache-prompt',
    '--swa-full',
    '--reasoning', 'off',
    '--no-webui'
)

Write-Host "Starting local Gemma llama-server on http://127.0.0.1:$Port (Ctrl+C to stop)..."
Write-Host "Configure %LocalAppData%\CopilotSkydive\.env with:"
Write-Host "  SKYDIVE_DECISION_BACKEND=local"
Write-Host "  SKYDIVE_DECISION_LOCAL_URL=http://127.0.0.1:$Port"
Write-Host "  SKYDIVE_CLOUD_DECISION_MODE=shadow   # shadow/off use 0ms deterministic fallback; set active to opt into 5-class semantic routing"

& $resolvedServer @argsList
exit $LASTEXITCODE
