<#
.SYNOPSIS
  一键配置华为 VR Glass 云端 AI 语音与多模态视觉助手（0 显存占用，热生效无需重启）
.EXAMPLE
  .\tools\configure-ai-assistant.ps1 -Provider qwen -ApiKey "sk-xxx"
  .\tools\configure-ai-assistant.ps1 -Provider deepseek -ApiKey "sk-xxx" -VisionProvider qwen -VisionApiKey "sk-yyy"
  .\tools\configure-ai-assistant.ps1 -Provider gemini -ApiKey "AIza..." -Voice "zh-CN-YunxiNeural"
#>
param(
    [ValidateSet("auto", "local_gateway", "qwen", "gemini", "openai", "deepseek", "doubao", "custom")]
    [string]$Provider = "",
    [string]$ApiKey = "",
    [string]$BaseUrl = "",
    [string]$Model = "",
    [string]$VisionProvider = "",
    [string]$VisionApiKey = "",
    [string]$VisionModel = "",
    [ValidateSet("", "zh-CN-XiaoxiaoNeural", "zh-CN-YunxiNeural", "zh-CN-XiaoyiNeural", "zh-CN-YunjianNeural")]
    [string]$Voice = "",
    [switch]$OpenInNotepad
)

$ErrorActionPreference = "Stop"
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$cfgPath = Join-Path $workspaceRoot "config\hvr_ai_assistant.json"

if (-not (Test-Path $cfgPath)) {
    throw "未找到配置文件: $cfgPath"
}

if ($OpenInNotepad -or (-not $Provider -and -not $ApiKey -and -not $Voice)) {
    Write-Host "[HVR-AI] 正在打开 AI 助手配置文件: $cfgPath" -ForegroundColor Cyan
    Write-Host "  支持厂商预设: qwen (通义千问, 含视觉) | gemini (含视觉) | openai (GPT-4o, 含视觉) | deepseek | doubao" -ForegroundColor Gray
    Write-Host "  只需填写 active_provider 与 api_key 保存即可立即在 VR 眼镜中生效（无需重启）！" -ForegroundColor Green
    Start-Process notepad.exe -ArgumentList "`"$cfgPath`""
    exit 0
}

$cfg = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json

if ($Provider) {
    if ($Provider -eq "custom") {
        $cfg.active_provider = "custom"
    } else {
        $cfg.active_provider = $Provider
    }
}
if ($ApiKey) { $cfg.api_key = $ApiKey.Trim() }
if ($BaseUrl) { $cfg.base_url = $BaseUrl.Trim() }
if ($Model) { $cfg.model = $Model.Trim() }
if ($VisionProvider) { $cfg.vision_provider = $VisionProvider.Trim() }
if ($VisionApiKey) { $cfg.vision_api_key = $VisionApiKey.Trim() }
if ($VisionModel) { $cfg.vision_model = $VisionModel.Trim() }
if ($Voice) { $cfg.tts_voice = $Voice.Trim() }

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$jsonOut = $cfg | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($cfgPath, $jsonOut, $utf8NoBom)

Write-Host "[HVR-AI] 云端 AI 语音助手配置已更新并立即热生效！" -ForegroundColor Green
Write-Host "  active_provider : $($cfg.active_provider)"
Write-Host "  tts_voice       : $($cfg.tts_voice)"
Write-Host "  api_key 已配置  : $([bool]$cfg.api_key)"
