[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$SkipValidation,
    [switch]$SkipInstaller,
    [switch]$ReusePiBuild,
    [switch]$DeployToRelease,
    [string]$WikiSourceRoot = 'D:\Stellari\Wiki'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'src\StellarisAIBridge.App\StellarisAIBridge.App.csproj'
$solution = Join-Path $root 'StellarisAIBridge.sln'
$piRoot = Join-Path $root 'pi-web-0.7.16'
$stellarisSkillsRoot = Join-Path $root 'skills'
$installerScript = Join-Path $root 'installer\StellarisAIBridge.iss'
$artifacts = Join-Path $root 'artifacts'
$staging = Join-Path $artifacts 'release-staging'
$releaseDirectory = Join-Path $artifacts 'releases\v0.4.0'
$setupFile = Join-Path $releaseDirectory 'Stellaris-AI-Bridge-Setup-v0.4.0.exe'
$nodeVersion = 'v24.15.0'
$nodeArchiveName = "node-$nodeVersion-win-x64.zip"
$nodeDistribution = "https://nodejs.org/dist/$nodeVersion"
$downloads = Join-Path $artifacts 'downloads'
$toolchains = Join-Path $artifacts 'toolchains'
$nodeHome = Join-Path $toolchains "node-$nodeVersion-win-x64"
$buildHome = Join-Path $artifacts 'pi-build-home'
$installedRelease = Join-Path $root 'Release'

# The data source is read-only to the builder. Keep it outside the checkout so
# no generated directory reset/deployment can delete the selected dataset.
$wikiSourceRoot = [IO.Path]::GetFullPath($WikiSourceRoot)
$wikiSourcePrefix = $wikiSourceRoot.TrimEnd('\') + '\'
$workspacePrefix = [IO.Path]::GetFullPath($root).TrimEnd('\') + '\'
if ($wikiSourcePrefix.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase) -or
    $workspacePrefix.StartsWith($wikiSourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Wiki source must not overlap the checkout: $wikiSourceRoot"
}
$piAgentPackageRelativePath = 'node_modules\@earendil-works\pi-coding-agent'
$piAgentRuntimeAssets = @(
    'dist\core\export-html\template.css',
    'dist\core\export-html\template.html',
    'dist\core\export-html\template.js',
    'dist\core\export-html\vendor\highlight.min.js',
    'dist\core\export-html\vendor\marked.min.js',
    'dist\modes\interactive\assets\clankolas.png',
    'dist\modes\interactive\theme\dark.json',
    'dist\modes\interactive\theme\light.json',
    'dist\modes\interactive\theme\theme-schema.json'
)

function Assert-WorkspacePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $prefix = $root.TrimEnd('\') + '\'
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to modify a path outside the workspace: $full"
    }
    return $full
}

function Reset-Directory([string]$Path) {
    $full = Assert-WorkspacePath $Path
    if (Test-Path -LiteralPath $full) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $full | Out-Null
}

function Invoke-Checked([string]$Description, [scriptblock]$Action) {
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Get-PiSourceFingerprint {
    $sourceDirectories = @('app', 'components', 'hooks', 'lib', 'public') |
        ForEach-Object { Join-Path $piRoot $_ } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container }
    $sourceFiles = @($sourceDirectories | ForEach-Object {
        Get-ChildItem -LiteralPath $_ -Recurse -File
    })
    foreach ($fileName in @('package.json', 'package-lock.json', 'next.config.ts', 'tsconfig.json')) {
        $file = Join-Path $piRoot $fileName
        if (Test-Path -LiteralPath $file -PathType Leaf) { $sourceFiles += Get-Item -LiteralPath $file }
    }

    $records = $sourceFiles |
        Sort-Object FullName |
        ForEach-Object {
            $relative = $_.FullName.Substring($piRoot.Length).TrimStart('\').Replace('\', '/')
            $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            "$relative|$hash"
        }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($records -join "`n"))
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($algorithm.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally { $algorithm.Dispose() }
}

function Copy-PiAgentRuntimeAssets([string]$PiDestination) {
    $destinationRoot = Assert-WorkspacePath $PiDestination
    $sourcePackage = Join-Path $piRoot $piAgentPackageRelativePath
    $destinationPackage = Join-Path $destinationRoot $piAgentPackageRelativePath

    foreach ($relativePath in $piAgentRuntimeAssets) {
        $source = Join-Path $sourcePackage $relativePath
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Required pi-coding-agent runtime asset is missing: $source"
        }

        $destination = Join-Path $destinationPackage $relativePath
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
}

function Copy-PiRuntime([string]$Destination) {
    $destinationRoot = Assert-WorkspacePath $Destination
    $nodeDestination = Join-Path $destinationRoot 'runtime\node'
    $piDestination = Join-Path $destinationRoot 'pi-web'
    if (Test-Path -LiteralPath $piDestination) {
        Remove-Item -LiteralPath $piDestination -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $nodeDestination, $piDestination | Out-Null

    Copy-Item -LiteralPath (Join-Path $nodeHome 'node.exe') -Destination (Join-Path $nodeDestination 'node.exe') -Force
    Copy-Item -LiteralPath (Join-Path $nodeHome 'LICENSE') -Destination (Join-Path $nodeDestination 'LICENSE-node.txt') -Force
    Copy-Item -Path (Join-Path $piRoot '.next\standalone\*') -Destination $piDestination -Recurse -Force
    Copy-PiAgentRuntimeAssets $piDestination

    $staticDestination = Join-Path $piDestination '.next\static'
    New-Item -ItemType Directory -Force -Path $staticDestination | Out-Null
    Copy-Item -Path (Join-Path $piRoot '.next\static\*') -Destination $staticDestination -Recurse -Force
    if (Test-Path -LiteralPath (Join-Path $piRoot 'public')) {
        Copy-Item -LiteralPath (Join-Path $piRoot 'public') -Destination (Join-Path $piDestination 'public') -Recurse -Force
    }
}

function Copy-StellarisSkill([string]$Destination) {
    $destinationRoot = Assert-WorkspacePath $Destination
    $skillsDestination = Join-Path $destinationRoot 'skills'
    $requiredSkills = @('query-stellaris-save', 'query-stellaris-knowledge', 'query-stellaris-wiki', 'understand-stellaris-jargon')
    New-Item -ItemType Directory -Force -Path $skillsDestination | Out-Null
    foreach ($skillName in $requiredSkills) {
        $skillRoot = Join-Path $stellarisSkillsRoot $skillName
        $skillDestination = Assert-WorkspacePath (Join-Path $skillsDestination $skillName)
        if (-not (Test-Path -LiteralPath (Join-Path $skillRoot 'SKILL.md') -PathType Leaf)) {
            throw "Required Stellaris Skill is missing: $skillRoot"
        }
        if (Test-Path -LiteralPath $skillDestination) {
            Remove-Item -LiteralPath $skillDestination -Recurse -Force
        }
        Copy-Item -LiteralPath $skillRoot -Destination $skillsDestination -Recurse -Force
    }
}

function Copy-WikiData([string]$Destination) {
    $destinationRoot = Assert-WorkspacePath $Destination
    if (-not (Test-Path -LiteralPath $wikiSourceRoot -PathType Container)) {
        throw "Required Stellaris Wiki directory is missing: $wikiSourceRoot"
    }

    $requiredFiles = @(
        'stellaris_game_data.json',
        'stellaris_unified_fixed.json',
        'parsed\index-manifest.json',
        'parsed\index-status.json',
        'parsed\knowledge-index-manifest.json'
    )
    foreach ($relativePath in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $wikiSourceRoot $relativePath) -PathType Leaf)) {
            throw "Required Stellaris Wiki file is missing: $(Join-Path $wikiSourceRoot $relativePath)"
        }
    }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $wikiSourceRoot 'source') -Filter '*.xml' -File -ErrorAction SilentlyContinue)) {
        throw "No Stellaris Wiki XML source was found under: $(Join-Path $wikiSourceRoot 'source')"
    }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $wikiSourceRoot 'parsed\indexes') -Filter '*.sqlite3' -File -ErrorAction SilentlyContinue)) {
        throw "No Stellaris Wiki SQLite index was found under: $(Join-Path $wikiSourceRoot 'parsed\indexes')"
    }
    if (-not (Get-ChildItem -LiteralPath $wikiSourceRoot -Filter '*.txt' -File -ErrorAction SilentlyContinue)) {
        throw "No Stellaris Wiki terminology text file was found under: $wikiSourceRoot"
    }

    $wikiDestination = Join-Path $destinationRoot 'Wiki'
    New-Item -ItemType Directory -Force -Path $wikiDestination | Out-Null
    foreach ($entry in Get-ChildItem -LiteralPath $wikiSourceRoot -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $wikiDestination -Recurse -Force
    }
}

function Get-TestReleaseNodeProcesses {
    $installedNode = [IO.Path]::GetFullPath((Join-Path $installedRelease 'runtime\node\node.exe'))
    foreach ($process in Get-Process -Name 'node' -ErrorAction SilentlyContinue) {
        try {
            $processPath = [IO.Path]::GetFullPath($process.Path)
            if ($processPath.Equals($installedNode, [StringComparison]::OrdinalIgnoreCase)) {
                $process
            }
        }
        catch {
            # Ignore processes whose executable path is inaccessible. They cannot
            # be proven to belong to this installation and must never be stopped.
        }
    }
}

function Stop-StaleTestReleaseNodeProcesses {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        $processes = @(Get-TestReleaseNodeProcesses)
        if ($processes.Count -eq 0) { return }

        foreach ($process in $processes) {
            Write-Host "Stopping stale Pi Web process $($process.Id)..."
            Stop-Process -Id $process.Id -Force -ErrorAction Stop
        }
        Start-Sleep -Milliseconds 250
    }

    $remaining = @(Get-TestReleaseNodeProcesses)
    if ($remaining.Count -gt 0) {
        throw "Could not stop stale Pi Web processes: $($remaining.Id -join ', ')."
    }
}

function Prepare-TestReleaseDeployment {
    $runningApp = Get-Process -Name 'StellarisAIBridge' -ErrorAction SilentlyContinue
    if ($runningApp) {
        throw 'Stellaris AI Bridge is running. Close the application, then run build-test.cmd again.'
    }

    Stop-StaleTestReleaseNodeProcesses
}

function Remove-TestReleaseEntry([string]$Path) {
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        if (-not (Test-Path -LiteralPath $Path)) { return }
        try {
            Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            if ($attempt -eq 5) {
                throw "Could not replace test release entry '$Path'. Close applications or File Explorer windows using it. $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Install-TestRelease([string]$Source) {
    $sourceRoot = Assert-WorkspacePath $Source
    $destinationRoot = [IO.Path]::GetFullPath($installedRelease)
    $expectedDestination = [IO.Path]::GetFullPath((Join-Path $root 'Release'))
    if (-not $destinationRoot.Equals($expectedDestination, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to deploy the test build to an unexpected directory: $destinationRoot"
    }

    Prepare-TestReleaseDeployment

    New-Item -ItemType Directory -Force -Path $destinationRoot | Out-Null
    foreach ($entry in Get-ChildItem -LiteralPath $sourceRoot -Force) {
        $target = Assert-WorkspacePath (Join-Path $destinationRoot $entry.Name)
        if (Test-Path -LiteralPath $target) {
            if ($entry.Name -ieq 'Wiki') {
                Write-Host "Preserving existing test-release Wiki directory: $target"
                continue
            }
            Remove-TestReleaseEntry $target
        }
        Copy-Item -LiteralPath $entry.FullName -Destination $target -Recurse -Force
    }

    # The installer-owned unins000.* files are intentionally left in place.
    Test-ReleaseContents $destinationRoot
}

function Remove-BuildPaths([string]$Destination) {
    $destinationRoot = Assert-WorkspacePath $Destination
    $escapedRoot = $root.Replace('\', '\\')
    $slashRoot = $root.Replace('\', '/')
    $textExtensions = '.js', '.json', '.html', '.css', '.txt', '.md'
    $utf8NoBom = [Text.UTF8Encoding]::new($false)

    Get-ChildItem -LiteralPath $destinationRoot -Recurse -File |
        Where-Object { $_.Extension -in $textExtensions -and $_.Length -le 10MB } |
        ForEach-Object {
            $text = [IO.File]::ReadAllText($_.FullName, [Text.Encoding]::UTF8)
            $clean = $text.Replace($escapedRoot, '.').Replace($root, '.').Replace($slashRoot, '.')
            if ($clean -cne $text) {
                [IO.File]::WriteAllText($_.FullName, $clean, $utf8NoBom)
            }
        }
}

function Write-DependencyNotices([string]$Destination) {
    $licenseRoot = Join-Path $Destination 'THIRD-PARTY-LICENSES'
    New-Item -ItemType Directory -Force -Path $licenseRoot | Out-Null
    Copy-Item -LiteralPath (Join-Path $piRoot 'LICENSE') -Destination (Join-Path $licenseRoot 'pi-web-LICENSE.txt') -Force
    Copy-Item -LiteralPath (Join-Path $nodeHome 'LICENSE') -Destination (Join-Path $licenseRoot 'Node.js-LICENSE.txt') -Force

    $runtimeRoot = Join-Path $Destination 'pi-web'
    $notices = [Collections.Generic.List[string]]::new()
    $notices.Add('Bundled production npm packages (name, version, declared license):')
    $index = 0
    Get-ChildItem -LiteralPath (Join-Path $runtimeRoot 'node_modules') -Recurse -Filter package.json -File |
        Sort-Object FullName |
        ForEach-Object {
            try {
                $package = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                if ([string]::IsNullOrWhiteSpace($package.name) -or [string]::IsNullOrWhiteSpace($package.version)) { return }
                $license = if ($package.license -is [string]) { $package.license } else { 'see package metadata' }
                $notices.Add("$($package.name) $($package.version) - $license")

                $relativeDirectory = $_.DirectoryName.Substring($runtimeRoot.Length).TrimStart('\')
                $sourceDirectory = Join-Path $piRoot $relativeDirectory
                if (-not (Test-Path -LiteralPath $sourceDirectory)) { return }
                $licenseFile = Get-ChildItem -LiteralPath $sourceDirectory -File |
                    Where-Object { $_.Name -match '^(LICENSE|LICENCE|NOTICE)(\..*)?$' } |
                    Select-Object -First 1
                if ($licenseFile) {
                    $index++
                    $safeName = ($package.name -replace '[^A-Za-z0-9._-]', '_')
                    Copy-Item -LiteralPath $licenseFile.FullName `
                        -Destination (Join-Path $licenseRoot ("npm-{0:D4}-{1}-{2}" -f $index, $safeName, $licenseFile.Name)) `
                        -Force
                }
            }
            catch {
                throw "Could not collect license metadata from $($_.FullName): $($_.Exception.Message)"
            }
        }
    $notices | Sort-Object -Unique | Set-Content -LiteralPath (Join-Path $licenseRoot 'npm-dependencies.txt') -Encoding UTF8
}

function Test-StandaloneServer([string]$Destination) {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()

    $token = ([Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N'))
    $smokeRoot = Join-Path $artifacts 'standalone-smoke'
    Reset-Directory $smokeRoot
    $archive = Join-Path $smokeRoot 'campaign-alpha'
    $agent = Join-Path $smokeRoot 'pi-agent'
    New-Item -ItemType Directory -Force -Path $archive, $agent | Out-Null

    $oldEnvironment = @{
        HOSTNAME = $env:HOSTNAME
        PORT = $env:PORT
        NODE_ENV = $env:NODE_ENV
        NEXT_TELEMETRY_DISABLED = $env:NEXT_TELEMETRY_DISABLED
        STELLARIS_SESSION_TOKEN = $env:STELLARIS_SESSION_TOKEN
        PI_CODING_AGENT_DIR = $env:PI_CODING_AGENT_DIR
        PI_WEB_NO_OPEN = $env:PI_WEB_NO_OPEN
        STELLARIS_SKILLS_PATH = $env:STELLARIS_SKILLS_PATH
        STELLARIS_WIKI_PATH = $env:STELLARIS_WIKI_PATH
        STELLARIS_KNOWLEDGE_PATH = $env:STELLARIS_KNOWLEDGE_PATH
    }
    $env:HOSTNAME = '127.0.0.1'
    $env:PORT = [string]$port
    $env:NODE_ENV = 'production'
    $env:NEXT_TELEMETRY_DISABLED = '1'
    $env:STELLARIS_SESSION_TOKEN = $token
    $env:PI_CODING_AGENT_DIR = $agent
    $env:PI_WEB_NO_OPEN = '1'
    $env:STELLARIS_SKILLS_PATH = Join-Path $Destination 'skills'
    $env:STELLARIS_WIKI_PATH = Join-Path $Destination 'Wiki'
    $env:STELLARIS_KNOWLEDGE_PATH = Join-Path $Destination 'Wiki'

    $process = $null
    try {
        $startInfo = [Diagnostics.ProcessStartInfo]::new()
        $startInfo.FileName = Join-Path $Destination 'runtime\node\node.exe'
        $startInfo.WorkingDirectory = $Destination
        $startInfo.Arguments = '"pi-web\server.js"'
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        $process = [Diagnostics.Process]::Start($startInfo)

        $healthUri = "http://127.0.0.1:$port/api/stellaris/health"
        $headers = @{ 'X-Stellaris-Token' = $token }
        $health = $null
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while ([DateTime]::UtcNow -lt $deadline -and -not $health) {
            if ($process.HasExited) {
                throw "Standalone Pi Web exited with $($process.ExitCode): $($process.StandardError.ReadToEnd())"
            }
            try { $health = Invoke-RestMethod -Uri $healthUri -Headers $headers -TimeoutSec 2 }
            catch { Start-Sleep -Milliseconds 200 }
        }
        if (-not $health -or $health.v -ne 1 -or -not $health.ready) {
            throw 'Standalone Pi Web did not become healthy.'
        }

        try {
            Invoke-WebRequest -UseBasicParsing -Uri $healthUri -TimeoutSec 2 | Out-Null
            throw 'The standalone health endpoint accepted a request without a token.'
        }
        catch {
            if ($_.Exception.Response.StatusCode.value__ -ne 401) { throw }
        }

        $contextBody = @{
            v = 1
            displayName = 'campaign-alpha'
            archiveDirectory = $archive
        } | ConvertTo-Json
        Invoke-RestMethod -Method Post `
            -Uri "http://127.0.0.1:$port/api/stellaris/control/context" `
            -Headers $headers -ContentType 'application/json' -Body $contextBody | Out-Null
        $context = Invoke-RestMethod -Uri "http://127.0.0.1:$port/api/stellaris/context" -Headers $headers
        if ($context.displayName -ne 'campaign-alpha' -or -not (Test-Path -LiteralPath (Join-Path $archive '.pi\sessions'))) {
            throw 'Standalone Pi Web context locking smoke test failed.'
        }

        # Starting a provider-free session exercises pi-coding-agent's dynamic
        # runtime assets (including the built-in dark/light theme JSON files).
        $sessionBody = @{
            cwd = $archive
            type = 'ensure_session'
        } | ConvertTo-Json
        $session = Invoke-RestMethod -Method Post `
            -Uri "http://127.0.0.1:$port/api/agent/new" `
            -Headers $headers -ContentType 'application/json' -Body $sessionBody
        if (-not $session.success -or [string]::IsNullOrWhiteSpace($session.sessionId)) {
            throw 'Standalone Pi Web could not start a provider-free agent session.'
        }

        $skills = Invoke-RestMethod `
            -Uri "http://127.0.0.1:$port/api/skills?cwd=$([Uri]::EscapeDataString($archive))" `
            -Headers $headers
        if (-not ($skills.skills | Where-Object { $_.name -eq 'query-stellaris-save' })) {
            $details = $skills | ConvertTo-Json -Depth 8 -Compress
            throw "Standalone Pi Web did not discover the bundled Stellaris query Skill. API response: $details"
        }
        if (-not ($skills.skills | Where-Object { $_.name -eq 'query-stellaris-knowledge' })) {
            $details = $skills | ConvertTo-Json -Depth 8 -Compress
            throw "Standalone Pi Web did not discover the bundled Stellaris knowledge Skill. API response: $details"
        }
        if (-not ($skills.skills | Where-Object { $_.name -eq 'query-stellaris-wiki' })) {
            $details = $skills | ConvertTo-Json -Depth 8 -Compress
            throw "Standalone Pi Web did not discover the bundled Stellaris Wiki Skill. API response: $details"
        }
        if (-not ($skills.skills | Where-Object { $_.name -eq 'understand-stellaris-jargon' })) {
            $details = $skills | ConvertTo-Json -Depth 8 -Compress
            throw "Standalone Pi Web did not discover the bundled Stellaris player-jargon Skill. API response: $details"
        }

        $toolsBody = @{ type = 'get_tools' } | ConvertTo-Json
        $tools = Invoke-RestMethod -Method Post `
            -Uri "http://127.0.0.1:$port/api/agent/$($session.sessionId)" `
            -Headers $headers -ContentType 'application/json' -Body $toolsBody
        if (-not ($tools.data | Where-Object { $_.name -eq 'stellaris_save_query' -and $_.active })) {
            throw 'Standalone Pi Web did not register the active stellaris_save_query tool.'
        }
        if (-not ($tools.data | Where-Object { $_.name -eq 'stellaris_knowledge_query' -and $_.active })) {
            throw 'Standalone Pi Web did not register the active stellaris_knowledge_query tool.'
        }
        if (-not ($tools.data | Where-Object { $_.name -eq 'stellaris_wiki_query' -and $_.active })) {
            throw 'Standalone Pi Web did not register the active stellaris_wiki_query tool.'
        }
    }
    finally {
        if ($process -and -not $process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }
        if ($process) { $process.Dispose() }
        foreach ($key in $oldEnvironment.Keys) {
            Set-Item -Path "Env:$key" -Value $oldEnvironment[$key]
        }
    }
}

function Test-WikiContents([string]$Destination) {
    $wikiRoot = Join-Path $Destination 'Wiki'
    $requiredFiles = @(
        'stellaris_game_data.json',
        'stellaris_unified_fixed.json',
        'parsed\index-manifest.json',
        'parsed\index-status.json',
        'parsed\knowledge-index-manifest.json'
    )
    foreach ($relativePath in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $wikiRoot $relativePath) -PathType Leaf)) {
            throw "Release Wiki file is missing: $relativePath"
        }
    }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $wikiRoot 'source') -Filter '*.xml' -File -ErrorAction SilentlyContinue)) {
        throw 'Release Wiki XML source is missing.'
    }
    if (-not (Get-ChildItem -LiteralPath (Join-Path $wikiRoot 'parsed\indexes') -Filter '*.sqlite3' -File -ErrorAction SilentlyContinue)) {
        throw 'Release Wiki SQLite index is missing.'
    }
    if (-not (Get-ChildItem -LiteralPath $wikiRoot -Filter '*.txt' -File -ErrorAction SilentlyContinue)) {
        throw 'Release Wiki terminology text file is missing.'
    }
}

function Test-ReleaseContents([string]$Destination) {
    $requiredFiles = @(
        'StellarisAIBridge.exe',
        'Assets\stellaris-ai-bridge.ico',
        'Assets\stellaris-ai-bridge.png',
        'Assets\stellaris-ai-bridge-frame.png',
        'WebDashboard\index.html',
        'WebKnowledge\index.html',
        'WebSaveManager\index.html',
        'runtime\node\node.exe',
        'runtime\node\LICENSE-node.txt',
        'pi-web\server.js',
        'pi-web\.next\BUILD_ID',
        'skills\query-stellaris-save\SKILL.md',
        'skills\query-stellaris-save\agents\openai.yaml',
        'skills\query-stellaris-save\references\query-contract.md',
        'skills\query-stellaris-knowledge\SKILL.md',
        'skills\query-stellaris-knowledge\agents\openai.yaml',
        'skills\query-stellaris-knowledge\references\query-contract.md',
        'skills\query-stellaris-wiki\SKILL.md',
        'skills\query-stellaris-wiki\agents\openai.yaml',
        'skills\query-stellaris-wiki\references\query-contract.md',
        'skills\understand-stellaris-jargon\SKILL.md',
        'skills\understand-stellaris-jargon\agents\openai.yaml',
        'skills\understand-stellaris-jargon\references\player-jargon.md',
        'THIRD-PARTY-LICENSES\pi-web-LICENSE.txt',
        'THIRD-PARTY-LICENSES\Node.js-LICENSE.txt',
        'THIRD-PARTY-LICENSES\npm-dependencies.txt'
    )
    $requiredFiles += @($piAgentRuntimeAssets | ForEach-Object {
        Join-Path (Join-Path 'pi-web' $piAgentPackageRelativePath) $_
    })
    foreach ($file in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Destination $file))) {
            throw "Required release input is missing: $file"
        }
    }
    Test-WikiContents $Destination
    if (-not (Get-ChildItem -LiteralPath (Join-Path $Destination 'pi-web\.next\static') -Recurse -File)) {
        throw 'Pi Web static assets were not copied.'
    }

    $wikiIndexesRoot = [IO.Path]::GetFullPath((Join-Path $Destination 'Wiki\parsed\indexes')).TrimEnd('\') + '\'
    $forbiddenFiles = Get-ChildItem -LiteralPath $Destination -Recurse -File | Where-Object {
        $isBundledWikiIndex = $_.FullName.StartsWith($wikiIndexesRoot, [StringComparison]::OrdinalIgnoreCase)
        $_.Name -match '^(appsettings\.json|active-save\.json|credentials\.dat)$' -or
        (($_.Extension -in '.pdb', '.sqlite', '.sqlite3', '.db', '.jsonl', '.map') -and -not $isBundledWikiIndex) -or
        $_.FullName -match '[\\/]\.next[\\/]cache[\\/]' -or
        $_.FullName -match '[\\/](pi-agent|pi-webview2)[\\/]'
    }
    if ($forbiddenFiles) {
        throw "Release staging contains forbidden files: $($forbiddenFiles.FullName -join ', ')"
    }

    $secretPatterns = @(
        'sk-[A-Za-z0-9_-]{32,}',
        'AIza[0-9A-Za-z_-]{30,}',
        'xox[baprs]-[0-9A-Za-z-]{20,}',
        'gh[pousr]_[0-9A-Za-z]{30,}'
    )
    $buildPathPatterns = @(
        [Regex]::Escape($root.Replace('\', '\\')),
        [Regex]::Escape($root),
        [Regex]::Escape($root.Replace('\', '/'))
    )
    $textExtensions = '.js', '.json', '.html', '.css', '.txt', '.md'
    Get-ChildItem -LiteralPath $Destination -Recurse -File |
        Where-Object { $_.Extension -in $textExtensions -and $_.Length -le 10MB } |
        ForEach-Object {
            $text = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8
            foreach ($pattern in $secretPatterns + $buildPathPatterns) {
                if ($text -match $pattern) {
                    throw "Release staging contains a secret-like value or build path in $($_.FullName)."
                }
            }
        }

    $reportedVersion = (& (Join-Path $Destination 'runtime\node\node.exe') --version).Trim()
    if ($reportedVersion -ne $nodeVersion) {
        throw "Bundled Node version mismatch: expected $nodeVersion, found $reportedVersion."
    }
}

if ($DeployToRelease) {
    $SkipInstaller = $true
    Prepare-TestReleaseDeployment
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet SDK was not found. Install the .NET 8 SDK and try again.'
}

$iscc = $null
if (-not $SkipInstaller) {
    $isccCandidates = @(
        $env:INNO_SETUP_COMPILER,
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $iscc) {
        throw 'Inno Setup 6 compiler ISCC.exe was not found. Install Inno Setup 6, set INNO_SETUP_COMPILER, or use -SkipInstaller.'
    }
}

New-Item -ItemType Directory -Force -Path $downloads, $toolchains, $releaseDirectory | Out-Null
$shaSumsPath = Join-Path $downloads 'SHASUMS256.txt'
$nodeArchivePath = Join-Path $downloads $nodeArchiveName
Invoke-WebRequest -UseBasicParsing -Uri "$nodeDistribution/SHASUMS256.txt" -OutFile $shaSumsPath
if (-not (Test-Path -LiteralPath $nodeArchivePath)) {
    Invoke-WebRequest -UseBasicParsing -Uri "$nodeDistribution/$nodeArchiveName" -OutFile $nodeArchivePath
}
$officialLine = Get-Content -LiteralPath $shaSumsPath | Where-Object { $_ -match "\s+$([Regex]::Escape($nodeArchiveName))$" } | Select-Object -First 1
if (-not $officialLine) { throw "Official SHA-256 entry was not found for $nodeArchiveName." }
$officialHash = ($officialLine -split '\s+')[0].ToUpperInvariant()
$downloadHash = (Get-FileHash -LiteralPath $nodeArchivePath -Algorithm SHA256).Hash.ToUpperInvariant()
if ($downloadHash -ne $officialHash) {
    throw "Official Node SHA-256 verification failed for $nodeArchiveName."
}

if (-not (Test-Path -LiteralPath (Join-Path $nodeHome 'node.exe'))) {
    if (Test-Path -LiteralPath $nodeHome) {
        $checkedNodeHome = Assert-WorkspacePath $nodeHome
        Remove-Item -LiteralPath $checkedNodeHome -Recurse -Force
    }
    Expand-Archive -LiteralPath $nodeArchivePath -DestinationPath $toolchains -Force
}
$actualNodeVersion = (& (Join-Path $nodeHome 'node.exe') --version).Trim()
if ($actualNodeVersion -ne $nodeVersion) {
    throw "Downloaded Node version mismatch: expected $nodeVersion, found $actualNodeVersion."
}

if ($ReusePiBuild) {
    $standaloneRoot = Join-Path $piRoot '.next\standalone'
    $fingerprintFile = Join-Path $standaloneRoot '.stellaris-source.sha256'
    $currentFingerprint = Get-PiSourceFingerprint
    $builtFingerprint = if (Test-Path -LiteralPath $fingerprintFile -PathType Leaf) {
        (Get-Content -LiteralPath $fingerprintFile -Raw -Encoding UTF8).Trim()
    } else { '' }
    if (-not (Test-Path -LiteralPath (Join-Path $standaloneRoot 'server.js') -PathType Leaf) -or
        -not $builtFingerprint.Equals($currentFingerprint, [StringComparison]::OrdinalIgnoreCase)) {
        Write-Host 'Existing Pi Web standalone build is missing or stale; rebuilding instead of reusing it.'
        $ReusePiBuild = $false
    }
}
if (-not $ReusePiBuild) {
    Reset-Directory $buildHome
    $oldPath = $env:PATH
    $oldUserProfile = $env:USERPROFILE
    $oldHome = $env:HOME
    $oldAgentDir = $env:PI_CODING_AGENT_DIR
    $oldTelemetry = $env:NEXT_TELEMETRY_DISABLED
    $oldNodeOptions = $env:NODE_OPTIONS
    try {
        $env:PATH = "$nodeHome;$oldPath"
        $env:USERPROFILE = $buildHome
        $env:HOME = $buildHome
        $env:PI_CODING_AGENT_DIR = Join-Path $buildHome 'pi-agent'
        $env:NEXT_TELEMETRY_DISABLED = '1'
        $env:NODE_OPTIONS = '--max-old-space-size=768 --max-semi-space-size=16'
        New-Item -ItemType Directory -Force -Path $env:PI_CODING_AGENT_DIR | Out-Null

        Push-Location $piRoot
        try {
            Invoke-Checked 'npm ci' { & (Join-Path $nodeHome 'npm.cmd') ci --cache (Join-Path $buildHome 'npm-cache') }
            Invoke-Checked 'Pi Web typecheck' { & (Join-Path $nodeHome 'npm.cmd') run typecheck }
            if (-not $SkipTests) {
                Invoke-Checked 'Pi Web tests' { & (Join-Path $nodeHome 'npm.cmd') test }
            }
            Invoke-Checked 'Pi Web production build' { & (Join-Path $nodeHome 'npm.cmd') run build }
            $fingerprint = Get-PiSourceFingerprint
            Set-Content -LiteralPath (Join-Path $piRoot '.next\standalone\.stellaris-source.sha256') -Value $fingerprint -Encoding ASCII
        }
        finally { Pop-Location }
    }
    finally {
        $env:PATH = $oldPath
        $env:USERPROFILE = $oldUserProfile
        $env:HOME = $oldHome
        $env:PI_CODING_AGENT_DIR = $oldAgentDir
        $env:NEXT_TELEMETRY_DISABLED = $oldTelemetry
        $env:NODE_OPTIONS = $oldNodeOptions
    }
}

# Keep the standalone tree itself runnable for local/debug hosting, and make
# -ReusePiBuild safe even when it reuses an older trace missing dynamic assets.
Copy-PiAgentRuntimeAssets (Join-Path $piRoot '.next\standalone')

if (-not $SkipTests) {
    Invoke-Checked '.NET tests' { & dotnet test $solution -c Release --nologo }
}

Reset-Directory $staging
Invoke-Checked '.NET publish' {
    & dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        -o $staging
}

$stagingRoot = Assert-WorkspacePath $staging
Get-ChildItem -LiteralPath $stagingRoot -Recurse -File -Filter '*.pdb' | Remove-Item -Force

    Copy-PiRuntime $staging
    Copy-StellarisSkill $staging
    Copy-WikiData $staging
    Remove-BuildPaths $staging
Write-DependencyNotices $staging
foreach ($document in @('README.md', 'THIRD-PARTY-NOTICES.txt', 'RELEASE-NOTES-v0.4.0.md')) {
    Copy-Item -LiteralPath (Join-Path $root $document) -Destination (Join-Path $staging $document) -Force
    Copy-Item -LiteralPath (Join-Path $root $document) -Destination (Join-Path $releaseDirectory $document) -Force
}

if (-not $SkipValidation) {
    Test-ReleaseContents $staging
    Test-StandaloneServer $staging
}
else {
    Write-Host 'Release content and standalone validation skipped.'
}

# Keep normal build outputs runnable after this release preparation. These are
# build artifacts only; user data remains in LocalAppData, the archive, and the selected Wiki directory.
foreach ($configuration in @('Debug', 'Release')) {
    $output = Join-Path $root "src\StellarisAIBridge.App\bin\$configuration\net8.0-windows\win-x64"
    if (Test-Path -LiteralPath $output) {
        try {
            Copy-PiRuntime $output
        }
        catch {
            Write-Warning "Skipping local $configuration Pi Web output refresh: $($_.Exception.Message)"
        }
    }
}

if ($DeployToRelease) {
    Install-TestRelease $staging
    Write-Host "Test build deployed: $installedRelease"
}
elseif (-not $SkipInstaller) {
    Invoke-Checked 'Inno Setup compilation' { & $iscc $installerScript }
    if (-not (Test-Path -LiteralPath $setupFile)) { throw "Installer was not created: $setupFile" }
    $hash = (Get-FileHash -LiteralPath $setupFile -Algorithm SHA256).Hash
    "$hash *$(Split-Path -Leaf $setupFile)" | Set-Content -LiteralPath (Join-Path $releaseDirectory 'SHA256SUMS.txt') -Encoding UTF8
    Write-Host "Release complete: $setupFile"
    Write-Host "SHA-256: $hash"
}
else {
    Write-Host "Release staging complete: $staging"
}
