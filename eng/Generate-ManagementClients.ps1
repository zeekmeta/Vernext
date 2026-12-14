#requires -Version 7.0
param(
    [switch] $Check,
    [string] $ServerPath = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$outputRoot = Join-Path $repoRoot 'artifacts/contracts'
New-Item -ItemType Directory -Path $outputRoot -Force | Out-Null
$contractPath = Join-Path $outputRoot 'openapi.json'
$webClient = Join-Path $outputRoot 'api.d.ts'
$publisherClient = Join-Path $outputRoot 'ManagementClient.cs'
if ($ServerPath) { $ServerPath = (Resolve-Path -LiteralPath $ServerPath).Path }

function Invoke-Checked([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Sync-Client([string] $Generated, [string] $Destination) {
    # 固定换行与行尾空白，生成器输出不产生平台相关差异。
    $content = [IO.File]::ReadAllText($Generated).Replace("`r`n", "`n")
    $content = [regex]::Replace($content, '(?m)[\t ]+$', '').TrimEnd([char[]]"`r`n") + "`n"
    if ($Check) {
        if (!(Test-Path -LiteralPath $Destination) -or
            [IO.File]::ReadAllText($Destination).Replace("`r`n", "`n") -cne $content) {
            throw "Generated client is out of date: $Destination. Run eng/Generate-ManagementClients.ps1."
        }
    } else {
        [IO.File]::WriteAllText($Destination, $content, [Text.UTF8Encoding]::new($false))
    }
}

function Read-Contract([string] $Path) {
    $contract = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable
    if ($contract.openapi -cnotmatch '^3\.0\.\d+$') {
        throw "Expected OpenAPI 3.0.x in $Path."
    }
    $upload = $contract.paths.'/api/apps/{appId}/releases/{releaseId}/artifacts/{rid}'.put
    $schema = $upload.requestBody.content.'application/octet-stream'.schema
    if ($upload.operationId -cne 'UploadArtifact' -or $schema.type -cne 'string' -or $schema.format -cne 'binary') {
        throw "Expected UploadArtifact PUT with an application/octet-stream binary string in $Path."
    }
    return $contract
}

function Assert-ContractValue([System.Text.Json.Nodes.JsonNode] $Managed,
                              [System.Text.Json.Nodes.JsonNode] $Native, [string] $Path = '$') {
    # 对象属性无顺序语义；数组顺序和所有字段值都属于契约，差异按 JSON Pointer 定位。
    if ([System.Text.Json.Nodes.JsonNode]::DeepEquals($Managed, $Native)) { return }
    if ($Managed -is [System.Text.Json.Nodes.JsonObject] -and $Native -is [System.Text.Json.Nodes.JsonObject]) {
        foreach ($property in $Managed) {
            $child = "$Path/$($property.Key.Replace('~', '~0').Replace('/', '~1'))"
            if (!$Native.ContainsKey($property.Key)) { throw "Native OpenAPI is missing $child." }
            Assert-ContractValue $property.Value $Native[$property.Key] $child
        }
        foreach ($property in $Native) {
            if (!$Managed.ContainsKey($property.Key)) {
                $child = "$Path/$($property.Key.Replace('~', '~0').Replace('/', '~1'))"
                throw "Native OpenAPI has an unexpected property at $child."
            }
        }
    }
    elseif ($Managed -is [System.Text.Json.Nodes.JsonArray] -and $Native -is [System.Text.Json.Nodes.JsonArray]) {
        if ($Managed.Count -ne $Native.Count) { throw "OpenAPI array lengths differ at $Path." }
        for ($index = 0; $index -lt $Managed.Count; $index++) {
            Assert-ContractValue $Managed[$index] $Native[$index] "$Path/$index"
        }
    }
    throw "Native and managed OpenAPI values differ at $Path."
}

Push-Location $repoRoot
try {
    Invoke-Checked 'npm' @('--prefix', 'server/web', 'ci')
    Invoke-Checked 'dotnet' @('tool', 'restore')
    Invoke-Checked 'dotnet' @('run', '--project', 'server/src/Vernext.Server.csproj',
        '-c', 'Release', '--no-launch-profile', '--', '--export-api', $contractPath)
    $managed = Read-Contract $contractPath
    if ($ServerPath) {
        $nativePath = Join-Path $outputRoot 'openapi-native.json'
        Invoke-Checked $ServerPath @('--export-api', $nativePath)
        $native = Read-Contract $nativePath
        Assert-ContractValue ([System.Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($contractPath))) `
            ([System.Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($nativePath)))
        Write-Host 'Native and managed OpenAPI exports agree in full.'
    }
    Invoke-Checked 'npm' @('--prefix', 'server/web', 'exec', '--', 'openapi-typescript', $contractPath, '-o', $webClient)
    Invoke-Checked 'dotnet' @('nswag', 'openapi2csclient', "/input:$contractPath", "/output:$publisherClient",
        '/namespace:Vernext.Publisher.Api', '/classname:ManagementClient', '/JsonLibrary:SystemTextJson',
        '/UseBaseUrl:false', '/GenerateClientInterfaces:false', '/GenerateOptionalParameters:true')
    Sync-Client $webClient (Join-Path $repoRoot 'server/web/src/generated/api.d.ts')
    Sync-Client $publisherClient (Join-Path $repoRoot 'publisher/src/Generated/ManagementClient.cs')
    Write-Host $(if ($Check) { 'Management clients match the server contract.' } else { 'Management clients generated.' })
}
finally { Pop-Location }
