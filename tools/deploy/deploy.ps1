# One-step deploy of Paddockside to Azure (5 Dec 2026).
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools/deploy/deploy.ps1            run it all
#   ... deploy.ps1 -Check         only the checks: git, Azure sign-in, live build, logs reachable; changes nothing
#   ... deploy.ps1 -SkipTests     skip the tests (only when they've just passed)
#   ... deploy.ps1 -Rollback      put the last good package back (the database is NOT rolled back)
# Order (each stops everything if it fails): checks, tests, both database updates, publish and package, stop, deploy, start,
# wait for the new build number, smoke tests, then the logs since the deploy started.
# Needs an Azure sign-in (az login): the database updates use its access token (PADDOCKSIDE_SQL_TOKEN, see DesignTimeAccessToken),
# so there is no browser pop-up and it can run unattended.
# Leaves artifacts/deploy/last.json (the result) and a log per run. Exit 0 = live and clean, 2 = live but the logs need a look,
# 1 = stopped (the stage is named).
param([switch]$SkipTests, [switch]$Rollback, [switch]$Force, [switch]$Check)

$ErrorActionPreference = 'Stop'
$Sub = 'paddockside-dev'; $Rg = 'rg-paddockside-dev'; $App = 'app-paddockside-dev-cd63cr'; $Appi = 'appi-paddockside-dev'
$Site = 'https://app.paddockside.com.au'; $Www = 'https://www.paddockside.com.au'
$Db = 'Server=tcp:sql-paddockside-dev-cd63cr.database.windows.net,1433;Initial Catalog=paddockside;Encrypt=True;Connection Timeout=180'
$Root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Out = Join-Path $Root 'artifacts\deploy'
New-Item -ItemType Directory -Force $Out | Out-Null
$Started = Get-Date
$Log = Join-Path $Out ("deploy-{0:yyyyMMdd-HHmmss}.log" -f $Started)
$script:Stage = 'checks'
$script:Build = $null
$script:Notes = New-Object System.Collections.Generic.List[string]

function Say([string]$text) { $line = "{0:HH:mm:ss} {1}" -f (Get-Date), $text; Write-Host $line; Add-Content -Path $Log -Value $line }
function Note([string]$text) { $script:Notes.Add($text); Say "NOTE: $text" }

function Finish([int]$code, [string]$message) {
    $result = [ordered]@{
        ok = ($code -ne 1); code = $code; stage = $script:Stage; build = $script:Build; message = $message
        started = $Started.ToString('o'); finished = (Get-Date).ToString('o'); minutes = [math]::Round(((Get-Date) - $Started).TotalMinutes, 1)
        notes = @($script:Notes); log = $Log
    }
    [IO.File]::WriteAllText((Join-Path $Out 'last.json'), ($result | ConvertTo-Json -Depth 4))
    Say ($(if ($code -eq 1) { "STOPPED at $($script:Stage): $message" } else { $message }))
    exit $code
}

# Runs a program, shows and logs its output, and stops the deploy if it fails.
function Run([string]$exe, [string[]]$arguments, [string]$what) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    & $exe @arguments 2>&1 | ForEach-Object { $s = "$_"; Add-Content -Path $Log -Value $s; Write-Host $s }
    $code = $LASTEXITCODE; $ErrorActionPreference = $old
    if ($code -ne 0) { Finish 1 "$what failed (exit code $code). The log: $Log" }
}

# Runs a program and returns its output lines, without stopping (the caller decides).
function Lines([string]$exe, [string[]]$arguments) {
    $old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $lines = @(& $exe @arguments 2>$null | ForEach-Object { "$_" })
    $script:AskCode = $LASTEXITCODE; $ErrorActionPreference = $old
    return , $lines
}
function Ask([string]$exe, [string[]]$arguments) { return ((Lines $exe $arguments) -join "`n").Trim() }

function Served() {
    try { return Invoke-RestMethod -Uri "$Site/version.json" -Headers @{ 'Cache-Control' = 'no-cache' } -TimeoutSec 20 } catch { return $null }
}

function Status([string]$url, [string]$method = 'GET') {
    try { return [int](Invoke-WebRequest -Uri $url -Method $method -UseBasicParsing -TimeoutSec 60 -MaximumRedirection 0).StatusCode }
    catch { if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode } return 0 }
}

function Query([string]$kql) {
    $appId = Ask 'az' @('monitor', 'app-insights', 'component', 'show', '-g', $Rg, '-a', $Appi, '--query', 'appId', '-o', 'tsv')
    if (-not $appId) { return $null }
    $body = Join-Path $env:TEMP 'paddockside-deploy-query.json'
    [IO.File]::WriteAllText($body, (@{ query = $kql; timespan = 'PT2H' } | ConvertTo-Json -Compress))
    $json = Ask 'az' @('rest', '--method', 'post', '--url', "https://api.applicationinsights.io/v1/apps/$appId/query", '--resource', 'https://api.applicationinsights.io', '--body', "@$body", '--headers', 'Content-Type=application/json', '-o', 'json')
    if (-not $json) { return $null }
    return ($json | ConvertFrom-Json).tables[0]
}

Set-Location $Root
Say "Paddockside deploy started. Log: $Log"

# ---- Checks -------------------------------------------------------------------------------------------------------------
$branch = Ask 'git' @('rev-parse', '--abbrev-ref', 'HEAD')
if ($branch -ne 'main' -and -not $Rollback) { Finish 1 "This is branch '$branch'. Deploys go from main." }
# Files that never go in a commit (or only describe the project), so they don't count as uncommitted code.
$ignored = @('.claude/', 'src/Paddockside.Api/Paddockside.Api.csproj', 'src/Paddockside.Api/Properties/serviceDependencies.json', 'src/Paddockside.Api/Properties/serviceDependencies.local.json', 'docs/project/map.json')
$dirty = @((Lines 'git' @('status', '--porcelain')) | Where-Object { $_.Length -gt 3 } | ForEach-Object { $_.Substring(3).Trim('"') } | Where-Object { $ignored -notcontains $_ })
if ($dirty.Count -and -not $Rollback) { Finish 1 ("Uncommitted changes, so the build number wouldn't match the code: " + ($dirty -join ', ')) }
$csproj = Lines 'git' @('diff', '--', 'src/Paddockside.Api/Paddockside.Api.csproj')
if ($csproj | Where-Object { $_ -match '^[+-]\s' -and $_ -notmatch 'UserSecretsId' }) { Note 'The Api csproj has a change besides UserSecretsId; it is deployed as it is on disk.' }
$ahead = Ask 'git' @('rev-list', '--count', '@{u}..HEAD')
if ($ahead -match '^\d+$' -and [int]$ahead -gt 0) { Note "$ahead commit(s) not pushed to GitHub yet." }
if (Get-Process -Name 'Paddockside.Api' -ErrorAction SilentlyContinue) { Finish 1 'A local Paddockside.Api is running and would lock the Release build. Stop the local preview first.' }

Run 'az' @('account', 'set', '--subscription', $Sub) 'Choosing the paddockside-dev subscription (is the Azure sign-in current? run az login)'
$null = Ask 'az' @('account', 'get-access-token', '--resource', 'https://database.windows.net/', '--query', 'expiresOn', '-o', 'tsv')
if ($script:AskCode -ne 0) { Finish 1 'The Azure sign-in has lapsed. Run az login, then deploy again.' }

# The database only lets in listed addresses (the open "development" rule was removed 21 Dec 2026), and the database
# updates run from this computer. If this computer's internet address has changed, say how to add it rather than fail later.
$sqlServer = 'sql-paddockside-dev-cd63cr'
try { $myIp = (Invoke-RestMethod -Uri 'https://api.ipify.org' -TimeoutSec 15).ToString().Trim() } catch { $myIp = $null }
if ($myIp -and -not $Rollback) {
    $rules = Ask 'az' @('sql', 'server', 'firewall-rule', 'list', '-g', $Rg, '-s', $sqlServer, '-o', 'json')
    $toNumber = { param($ip) $b = ([Net.IPAddress]$ip).GetAddressBytes(); [Array]::Reverse($b); [BitConverter]::ToUInt32($b, 0) }
    $mine = & $toNumber $myIp
    $allowed = $false
    foreach ($rule in ($rules | ConvertFrom-Json)) { # Windows PowerShell hands back the whole list as one item: the loop unrolls it
        if ($rule.startIpAddress -ne '0.0.0.0' -and (& $toNumber $rule.startIpAddress) -le $mine -and $mine -le (& $toNumber $rule.endIpAddress)) { $allowed = $true }
    }
    if (-not $allowed) {
        Finish 1 ("This computer's internet address ($myIp) isn't allowed into the database, so the database update would fail. " +
            "Add it with: az sql server firewall-rule create -g $Rg -s $sqlServer -n dev-david-$(Get-Date -Format yyyyMMdd) --start-ip-address $myIp --end-ip-address $myIp   " +
            "(and delete the old dev-david rule), then deploy again.")
    }
}

$live = Served
if ($Check) {
    $script:Build = [int](Ask 'git' @('rev-list', '--count', 'HEAD'))
    $probe = Query 'requests | where timestamp > ago(1h) | count'
    if ($null -eq $probe) { Note 'Application Insights could not be read.' } else { Say "Application Insights: $($probe.rows[0][0]) requests in the last hour." }
    $script:Stage = 'done'
    Finish 0 "Checks passed. Live: build $(if ($live) { $live.number } else { 'not answering' }); this folder would deploy build $($script:Build)."
}

if ($Rollback) {
    $good = Join-Path $Out 'last-good.json'
    if (-not (Test-Path $good)) { Finish 1 'There is no earlier good package to roll back to.' }
    $g = Get-Content $good -Raw | ConvertFrom-Json
    $script:Build = $g.build
    $zip = $g.zip
    Say "Rolling back to build $($g.build) (live now: $($live.number)). The database stays as it is."
}
else {
    $script:Build = [int](Ask 'git' @('rev-list', '--count', 'HEAD'))
    $commit = Ask 'git' @('rev-parse', '--short', 'HEAD')
    Say "Deploying build $($script:Build) ($commit). Live now: $(if ($live) { $live.number } else { 'not answering' })."
    if ($live -and [string]$live.number -eq [string]$script:Build -and -not $Force) { $script:Stage = 'done'; Finish 0 "Build $($script:Build) is already live. Nothing to do (use -Force to deploy it again)." }

    # ---- Tests ----------------------------------------------------------------------------------------------------------
    if (-not $SkipTests) {
        $script:Stage = 'tests'
        Say 'Running the tests (domain, then isolation; never the live pipeline tests).'
        Run 'dotnet' @('test', 'tests/Paddockside.Domain.Tests', '--nologo', '-v', 'q') 'The domain tests'
        Run 'dotnet' @('test', 'tests/Paddockside.Isolation.Tests', '--nologo', '-v', 'q') 'The isolation tests'
    }

    # ---- Packages -------------------------------------------------------------------------------------------------------
    # Any package (or package of a package) with a known security hole. High or critical stops the deploy; lower ones go in
    # the build report the Health page reads.
    $script:Stage = 'packages'
    Say 'Checking the packages for known security holes.'
    $holes = @()
    foreach ($project in 'src/Paddockside.Api', 'src/Paddockside.Web') {
        $json = (Lines 'dotnet' @('list', $project, 'package', '--vulnerable', '--include-transitive', '--format', 'json')) -join "`n"
        if ($script:AskCode -ne 0) { Finish 1 "The package check couldn't run for $project." }
        $report = $json | ConvertFrom-Json
        foreach ($p in $report.projects) {
            foreach ($fw in @($p.frameworks)) {
                foreach ($pkg in @($fw.topLevelPackages) + @($fw.transitivePackages)) {
                    if (-not $pkg) { continue }
                    foreach ($v in @($pkg.vulnerabilities)) {
                        if ($v) { $holes += [ordered]@{ project = (Split-Path $project -Leaf); package = $pkg.id; version = $pkg.resolvedVersion; severity = $v.severity; advisory = $v.advisoryurl } }
                    }
                }
            }
        }
    }
    $holes = @($holes | Sort-Object { $_.package } -Unique)
    $serious = @($holes | Where-Object { $_.severity -in 'High', 'Critical' })
    if ($serious.Count) { Finish 1 ("Packages with a high or critical security hole: " + (($serious | ForEach-Object { "$($_.package) $($_.version) ($($_.severity))" }) -join ', ') + '. Update them, then deploy again.') }
    if ($holes.Count) { Note ("Packages with a lower-rated security hole: " + (($holes | ForEach-Object { "$($_.package) $($_.version) ($($_.severity))" }) -join ', ')) }
    else { Say 'No known security holes in the packages.' }

    # ---- Database -------------------------------------------------------------------------------------------------------
    $script:Stage = 'database'
    # The access token comes from the az sign-in and only lives in this process's environment; it is never shown or logged.
    $env:PADDOCKSIDE_SQL_TOKEN = Ask 'az' @('account', 'get-access-token', '--resource', 'https://database.windows.net/', '--query', 'accessToken', '-o', 'tsv')
    if (-not $env:PADDOCKSIDE_SQL_TOKEN) { Finish 1 'Could not get a database access token from the Azure sign-in. Run az login, then deploy again.' }
    foreach ($ctx in 'PaddocksideDbContext', 'PaddocksideIdentityDbContext') {
        Say "Database update: $ctx"
        Run 'dotnet' @('ef', 'database', 'update', '-p', 'src/Paddockside.Infrastructure', '-s', 'src/Paddockside.Infrastructure', '-c', $ctx, '--configuration', 'Release', '--connection', $Db) "The database update ($ctx)"
    }

    # ---- Publish and package ----------------------------------------------------------------------------------------------
    Remove-Item Env:PADDOCKSIDE_SQL_TOKEN -ErrorAction SilentlyContinue
    $script:Stage = 'publish'
    $pub = Join-Path $Root 'artifacts\publish'
    if (Test-Path $pub) { Remove-Item -Recurse -Force $pub }
    Run 'dotnet' @('publish', 'src/Paddockside.Api', '-c', 'Release', '-o', $pub, '--nologo') 'Publishing'
    $sdk = Ask 'dotnet' @('--version')
    [ordered]@{ build = $script:Build; commit = $commit; made = (Get-Date).ToUniversalTime().ToString('o'); sdk = $sdk; vulnerable = @($holes) } |
        ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $pub 'build-report.json') -Encoding utf8
    $zip = Join-Path $Out ("paddockside-{0}.zip" -f $script:Build)
    if (Test-Path $zip) { Remove-Item -Force $zip }
    $tar = Join-Path $env:SystemRoot 'System32\tar.exe' # Windows' own tar: Git's tar can come first on the path and can't read C:\ paths
    Run $tar @('-a', '-c', '-f', $zip, '-C', $pub, '.') 'Packaging'
    if ((Lines $tar @('-tf', $zip)) | Where-Object { $_ -match '\\' }) { Finish 1 'The package has backslash paths, which the Linux web app rejects.' }
    Say ("Package: {0:N1} MB" -f ((Get-Item $zip).Length / 1MB))
}

# ---- Deploy -------------------------------------------------------------------------------------------------------------
$script:Stage = 'deploy'
$deployedAt = (Get-Date).ToUniversalTime()
Run 'az' @('webapp', 'stop', '-g', $Rg, '-n', $App) 'Stopping the web app'
# The web app's .NET must match the package's (moved from 9 to 10 on 21 Dec 2026; a rollback may need the older one).
# Read from the package itself, and set through the REST API with a body file: a "|" on the az command line breaks in cmd.
$tarExe = Join-Path $env:SystemRoot 'System32\tar.exe'
$runtimeConfig = (Lines $tarExe @('-x', '-O', '-f', $zip, '*Paddockside.Api.runtimeconfig.json')) -join "`n"
$framework = try { $c = ($runtimeConfig | ConvertFrom-Json).runtimeOptions; @($c.framework) + @($c.frameworks) | Where-Object { $_ } | Select-Object -First 1 } catch { $null }
if (-not $framework) { Finish 1 'Could not read which .NET the package needs (Paddockside.Api.runtimeconfig.json).' }
$wanted = 'DOTNETCORE|{0}.{1}' -f ([version]$framework.version).Major, ([version]$framework.version).Minor
$current = Ask 'az' @('webapp', 'config', 'show', '-g', $Rg, '-n', $App, '--query', 'linuxFxVersion', '-o', 'tsv')
if ($current -ne $wanted) {
    Say "Switching the web app from $current to $wanted"
    $subId = Ask 'az' @('account', 'show', '--query', 'id', '-o', 'tsv')
    $body = Join-Path $env:TEMP 'paddockside-deploy-runtime.json'
    [IO.File]::WriteAllText($body, (@{ properties = @{ linuxFxVersion = $wanted } } | ConvertTo-Json -Compress))
    Run 'az' @('rest', '--method', 'patch', '--url', "https://management.azure.com/subscriptions/$subId/resourceGroups/$Rg/providers/Microsoft.Web/sites/$App/config/web?api-version=2023-12-01", '--body', "@$body", '--headers', 'Content-Type=application/json', '-o', 'none') 'Switching the web app''s .NET version'
    $now = Ask 'az' @('webapp', 'config', 'show', '-g', $Rg, '-n', $App, '--query', 'linuxFxVersion', '-o', 'tsv')
    if ($now -ne $wanted) { Finish 1 "The web app's .NET version is $now, not $wanted, after switching it." }
}
# Since .NET 10 the package holds two *.runtimeconfig.json files (the Api's and the browser app's), and without a named
# startup file Azure can't choose, so it serves its own welcome page instead (build 155, 21 Dec 2026).
$startup = 'dotnet Paddockside.Api.dll'
if ((Ask 'az' @('webapp', 'config', 'show', '-g', $Rg, '-n', $App, '--query', 'appCommandLine', '-o', 'tsv')) -ne $startup) {
    Say "Setting the web app's startup command to: $startup"
    Run 'az' @('webapp', 'config', 'set', '-g', $Rg, '-n', $App, '--startup-file', $startup, '-o', 'none') 'Setting the startup command'
}
Say 'Uploading (this takes a few minutes with no output).'
$old = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
& az webapp deploy -g $Rg -n $App --src-path $zip --type zip --clean true --restart true 2>&1 | ForEach-Object { $s = "$_"; Add-Content -Path $Log -Value $s; Write-Host $s }
$deployCode = $LASTEXITCODE; $ErrorActionPreference = $old
Run 'az' @('webapp', 'start', '-g', $Rg, '-n', $App) 'Starting the web app'
if ($deployCode -ne 0) { Note "az webapp deploy ended with exit code $deployCode; checking whether the new build came up anyway." }

# ---- Wait for the build -------------------------------------------------------------------------------------------------
$script:Stage = 'waiting'
$until = (Get-Date).AddMinutes(8); $seen = $null
while ((Get-Date) -lt $until) {
    $seen = Served
    if ($seen -and [string]$seen.number -eq [string]$script:Build) { break }
    Start-Sleep -Seconds 10
}
if (-not $seen -or [string]$seen.number -ne [string]$script:Build) {
    Finish 1 "The site didn't come up as build $($script:Build) within 8 minutes (it shows: $(if ($seen) { $seen.number } else { 'no answer' })). Try deploy.ps1 -Rollback if it stays down."
}
Say "Build $($script:Build) is live."
if (-not $Rollback) { [IO.File]::WriteAllText((Join-Path $Out 'last-good.json'), (@{ build = $script:Build; zip = $zip; at = (Get-Date).ToString('o') } | ConvertTo-Json)) }

# ---- Smoke tests --------------------------------------------------------------------------------------------------------
$script:Stage = 'smoke'
$checks = @(
    @{ name = 'App home page'; url = "$Site/"; method = 'GET'; want = 200 },
    @{ name = 'Postmark webhook refuses strangers'; url = "$Site/api/webhooks/postmark"; method = 'POST'; want = 401 },
    @{ name = 'Shopfront'; url = "$Www/"; method = 'GET'; want = 200 },
    @{ name = 'Sign-up switch'; url = "$Site/api/signup/open"; method = 'GET'; want = 200 }
)
$failed = @()
foreach ($c in $checks) {
    $got = Status $c.url $c.method
    Say ("{0}: {1} (want {2})" -f $c.name, $got, $c.want)
    if ($got -ne $c.want) { $failed += "$($c.name) answered $got, not $($c.want)" }
}
if ($failed.Count) { Finish 1 ("Live, but: " + ($failed -join '; ')) }

# ---- Logs ---------------------------------------------------------------------------------------------------------------
$script:Stage = 'logs'
Say 'Waiting 3 minutes for the logs to arrive, then checking everything since the deploy started.'
Start-Sleep -Seconds 180
$since = $deployedAt.ToString('yyyy-MM-ddTHH:mm:ssZ')
$harmless = "message !has 'Failed to determine the https port' and message !has 'row limiting'"
$ex = Query "exceptions | where timestamp > datetime($since) | summarize n=count() by type, m=substring(outerMessage,0,160) | order by n desc"
$warn = Query "traces | where timestamp > datetime($since) and severityLevel >= 2 and $harmless | summarize n=count() by m=substring(message,0,160) | order by n desc | take 10"
$fail = Query "requests | where timestamp > datetime($since) and toint(resultCode) >= 500 | summarize n=count() by name, resultCode | order by n desc"
if ($null -eq $ex -or $null -eq $warn -or $null -eq $fail) { Note 'Could not read Application Insights; the logs were not checked.' }
$problems = @()
foreach ($t in @(@{ n = 'Exception'; t = $ex }, @{ n = 'Server error'; t = $fail }, @{ n = 'Warning'; t = $warn })) {
    if ($t.t -and $t.t.rows.Count) { foreach ($r in $t.t.rows) { $problems += "$($t.n): " + ($r -join ' | ') } }
}
foreach ($p in $problems) { Say $p }

$script:Stage = 'done'
$minutes = [math]::Round(((Get-Date) - $Started).TotalMinutes, 1)
if ($problems | Where-Object { $_ -notlike 'Warning:*' }) { Finish 2 "Build $($script:Build) is live, but the logs show errors since the deploy ($minutes min). See the log." }
if ($problems.Count) { Finish 2 "Build $($script:Build) is live; no errors, but some warnings since the deploy ($minutes min)." }
Finish 0 "Build $($script:Build) is live and the logs are clean ($minutes min)."
