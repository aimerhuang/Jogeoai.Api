<#
.SYNOPSIS
估算或提交一个品牌的安卓网页采集运行。会话令牌取自 JOGEOAI_ADMIN_SESSION。
#>
param(
    [Parameter(Mandatory)][uri]$ApiBase,
    [Parameter(Mandatory)][guid]$SiteId,
    [Parameter(Mandatory)][guid[]]$PromptIds,
    [Parameter(Mandatory)]
    [ValidateSet('doubao', 'ernie', 'deepseek', 'qwen', 'zhipu_qingyan', 'kimi', 'tencent_yuanbao')]
    [string[]]$Platforms,
    [guid]$TenantId,
    [string]$IdempotencyKey = [guid]::NewGuid().ToString(),
    [switch]$EstimateOnly
)

$ErrorActionPreference = 'Stop'
if (!$ApiBase.IsAbsoluteUri -or $ApiBase.UserInfo -or $ApiBase.AbsolutePath -ne '/' -or $ApiBase.Query -or $ApiBase.Fragment -or
    !($ApiBase.Scheme -eq 'https' -or ($ApiBase.Scheme -eq 'http' -and $ApiBase.IsLoopback))) {
    throw 'ApiBase 应为 HTTPS 服务根地址，本机调试可使用回环 HTTP。'
}
if (!$env:JOGEOAI_ADMIN_SESSION) { throw '当前进程缺少 JOGEOAI_ADMIN_SESSION 系统管理员会话。' }
if (!$PromptIds.Count -or !$Platforms.Count -or $PromptIds -contains [guid]::Empty -or
    @($PromptIds | Sort-Object -Unique).Count -ne $PromptIds.Count -or
    @($Platforms | Sort-Object -Unique).Count -ne $Platforms.Count) {
    throw '请选择有效且不重复的提问与平台。'
}
$headers = @{ Authorization = "Bearer $env:JOGEOAI_ADMIN_SESSION" }
if ($TenantId) { $headers['X-Tenant-Id'] = $TenantId.ToString() }
$root = $ApiBase.GetLeftPart([System.UriPartial]::Authority)
$runs = "$root/api/v1/visibility-runs"
$platformCodes = @($Platforms | ForEach-Object { $_.ToLowerInvariant() })
$query = (@("promptCount=$($PromptIds.Count)") + @($platformCodes | ForEach-Object { "platformCodes=$_" })) -join '&'
$availability = Invoke-RestMethod -Uri "$root/api/v1/sites/$SiteId/web-collection/availability?$query" -Headers $headers -MaximumRedirection 0
if ($availability.supportedExecutors -notcontains 'android_browser') { throw '此 API 未声明安卓网页执行能力。' }
if ($EstimateOnly) { return $availability }
if (!$availability.canSubmit) { throw "该选择暂不可提交。$($availability.rejectionCode)" }
$expected = $PromptIds.Count * $platformCodes.Count
if ($availability.billable -ne $false -or $availability.expectedChecks -ne $expected) {
    throw '预检的计费或检查数与本次选择不符。'
}
$body = @{
    siteId = $SiteId
    promptIds = @($PromptIds)
    requiredWebExecutor = 'android_browser'
    platforms = @($platformCodes | ForEach-Object {
        @{ platformCode = $_; entryCode = "$_.consumer_web"; language = 'zh-CN'; channel = 'consumer_web' }
    })
} | ConvertTo-Json -Depth 4 -Compress
$headers['Idempotency-Key'] = $IdempotencyKey
Write-Host "本次建单幂等键 $IdempotencyKey"
$reply = Invoke-WebRequest -Uri $runs -Method Post -Headers $headers -ContentType 'application/json; charset=utf-8' -Body $body -UseBasicParsing -MaximumRedirection 0
$created = $reply.Content | ConvertFrom-Json
if ($reply.StatusCode -ne 202 -or !$created.runId -or $created.requiredWebExecutor -ne 'android_browser' -or $created.totalChecks -ne $expected) {
    throw "请核对建单回执和幂等键 $IdempotencyKey，运行 $($created.runId)。"
}
[pscustomobject]@{
    runId = $created.runId
    checks = $created.totalChecks
    requiredWebExecutor = $created.requiredWebExecutor
    idempotencyKey = $IdempotencyKey
    runUrl = "$runs/$($created.runId)"
    checksUrl = "$runs/$($created.runId)/checks"
}
