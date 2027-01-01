# Windows-only integration regression. Uses temporary fixtures, a unique AppId,
# an isolated HKCU key and silent setup; never installs into the real product/data dirs.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$IsccPath)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Run in a disposable Windows test VM with Inno Setup 6.' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('StellarisWikiUpgrade-' + [Guid]::NewGuid().ToString('N'))
$fixtureId = [Guid]::NewGuid().ToString()
$fixtureName = "StellarisWikiFixture-$fixtureId"
$key = "Software\StellarisWikiUpgradeTest\$fixtureId"
$registry = "HKCU:\$key"
$appDir = Join-Path $root 'app'
$legacy = Join-Path $root 'Stellari\Wiki'
$custom = Join-Path $root 'Stellaris\Wiki with spaces'
$empty = Join-Path $root 'empty Wiki'
$payload = Join-Path $root 'payload'
$wikiPayload = Join-Path $payload 'Wiki'
$output = Join-Path $root 'output'
$productionInstaller = Join-Path $PSScriptRoot '..\installer\StellarisAIBridge.iss'
$fixtureInstaller = Join-Path $root 'fixture.iss'
$oldInstaller = Join-Path $root 'previous.iss'
$exe = 'StellarisAIBridge.exe'

function Assert-Equal($Expected, $Actual, [string]$Message) {
    if ($Expected -cne $Actual) { throw "$Message (expected '$Expected', actual '$Actual')" }
}

function Snapshot([string]$Directory) {
    $prefix = $Directory.TrimEnd('\') + '\'
    return (@(Get-ChildItem -LiteralPath $Directory -Recurse -Force -File |
        Sort-Object FullName | ForEach-Object {
            "$($_.FullName.Substring($prefix.Length))|$((Get-FileHash -LiteralPath $_.FullName).Hash)"
        }) -join "`n")
}

function Run-Setup([string]$Setup, [string]$WikiDir = '') {
    $logPath = Join-Path $root ('setup-' + [Guid]::NewGuid().ToString('N') + '.log')
    $setupArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', ('/DIR="{0}"' -f $appDir), ('/LOG="{0}"' -f $logPath))
    if ($WikiDir) { $setupArgs += ('/WIKIDIR="{0}"' -f $WikiDir) }
    $process = Start-Process -FilePath $Setup -ArgumentList $setupArgs -PassThru -Wait
    Assert-Equal 0 $process.ExitCode 'Installer must succeed'
    $logText = Get-Content -LiteralPath $logPath -Raw
    # Inno Setup logs installation mode independently of OS architecture.
    if ($logText -notmatch '(?im)64-bit install mode:\s*Yes[ \t]*\r?$') {
        throw "Expected the production 64-bit install mode: $logPath"
    }
    return $logText
}

function Get-OnlyUninstallLog {
    $logs = @(Get-ChildItem -LiteralPath $appDir -Filter 'unins???.dat' -File)
    Assert-Equal 1 $logs.Count 'Expected exactly one uninstall log'
    return $logs[0].FullName
}

function Run-Uninstall {
    $uninstaller = [IO.Path]::ChangeExtension((Get-OnlyUninstallLog), '.exe')
    if (-not (Test-Path -LiteralPath $uninstaller -PathType Leaf)) { throw 'Fixture uninstaller not found.' }
    $process = Start-Process -FilePath $uninstaller -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -PassThru -Wait
    Assert-Equal 0 $process.ExitCode 'Uninstaller must succeed'
}

function Compile-Fixture([string]$Script, [string]$Name) {
    & $IsccPath "/O$output" "/F$Name" $Script
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for $Name" }
}

New-Item -ItemType Directory -Path $wikiPayload, $output -Force | Out-Null
try {
    # Dummy app executable, never launched by silent setup.
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\where.exe') -Destination (Join-Path $payload $exe)
    Set-Content -LiteralPath (Join-Path $wikiPayload 'source.json') -Value 'v0.4 fixture' -Encoding UTF8

    # The old installer uses the same overwrite/uninstall flags as the v0.4.0 release.
    @"
[Setup]
AppId={{$fixtureId}
AppName=$fixtureName
AppVersion=0.4.0
DefaultDirName=$appDir
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
[Files]
Source: "$payload\$exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "$wikiPayload\*"; DestDir: "$legacy"; Flags: ignoreversion recursesubdirs createallsubdirs uninsneveruninstall
"@ | Set-Content -LiteralPath $oldInstaller -Encoding UTF8
    Compile-Fixture $oldInstaller 'previous'
    $null = Run-Setup (Join-Path $output 'previous.exe')
    $originalUninstallLog = Get-OnlyUninstallLog
    Set-Content -LiteralPath (Join-Path $legacy 'source.json') -Value 'user-edited source' -Encoding UTF8
    New-Item -ItemType Directory -Path (Join-Path $legacy 'parsed\indexes') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $legacy 'parsed\indexes\user.sqlite3') -Value 'user index fixture' -Encoding UTF8
    $before = Snapshot $legacy

    # Compile the actual patched script with ONLY identity and directory constants
    # substituted to keep the test independent from the real installation.
    $script = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $productionInstaller).Path)
    $replacements = [ordered]@{
        '#define MyAppName "Stellaris AI Bridge"' = "#define MyAppName `"$fixtureName`""
        '#define MyAppVersion "0.4.0"' = '#define MyAppVersion "0.4.1"'
        'AppId={{AFB6C4F6-F0FB-41D9-AAE0-2D9E3D5B8170}' = "AppId={{$fixtureId}"
        '#define SourceDir "..\artifacts\release-staging"' = "#define SourceDir `"$payload`""
        '#define WikiSourceDir "..\artifacts\release-staging\Wiki"' = "#define WikiSourceDir `"$wikiPayload`""
        '#define LegacyWikiDir "D:\Stellari\Wiki"' = "#define LegacyWikiDir `"$legacy`""
        'Software\StellarisAIBridge' = $key
    }
    foreach ($entry in $replacements.GetEnumerator()) {
        if (-not $script.Contains($entry.Key)) { throw "Fixture replacement no longer matches: $($entry.Key)" }
        $script = $script.Replace($entry.Key, $entry.Value)
    }
    Set-Content -LiteralPath (Join-Path $wikiPayload 'source.json') -Value 'new packaged data' -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $wikiPayload 'new.json') -Value 'new bundle file' -Encoding UTF8
    [IO.File]::WriteAllText($fixtureInstaller, $script, [Text.UTF8Encoding]::new($true))
    Compile-Fixture $fixtureInstaller 'upgrade'
    $upgrade = Join-Path $output 'upgrade.exe'

    # Upgrade from old version: old source/index and extra files remain byte-for-byte identical.
    $upgradeLog = Run-Setup $upgrade
    Assert-Equal $originalUninstallLog (Get-OnlyUninstallLog) 'Upgrade must reuse the existing uninstall log'
    $appendMessage = '(?im)Will append to existing uninstall log:[ \t]*' + [regex]::Escape($originalUninstallLog) + '[ \t]*\r?$'
    if ($upgradeLog -notmatch $appendMessage) {
        throw 'Setup did not confirm appending to the original uninstall log.'
    }
    Assert-Equal $before (Snapshot $legacy) 'Upgrade must preserve entire existing dataset'
    Assert-Equal $legacy (Get-ItemPropertyValue -LiteralPath $registry -Name WikiRoot) 'Upgrade remembers legacy root'
    Run-Uninstall
    Assert-Equal $before (Snapshot $legacy) 'Uninstall must preserve legacy dataset'

    # Explicit fresh destination: install new bundle without modifying the original tree.
    $null = Run-Setup $upgrade $custom
    Assert-Equal $before (Snapshot $legacy) 'Selecting another root must not migrate old data'
    Assert-Equal $custom (Get-ItemPropertyValue -LiteralPath $registry -Name WikiRoot) 'Custom root recorded'
    Assert-Equal (Get-FileHash (Join-Path $wikiPayload 'new.json')).Hash (Get-FileHash (Join-Path $custom 'new.json')).Hash 'Fresh root seeded'
    Set-Content -LiteralPath (Join-Path $custom 'new.json') -Value 'user custom changes' -Encoding UTF8
    $customBefore = Snapshot $custom
    Run-Uninstall
    Assert-Equal $customBefore (Snapshot $custom) 'Custom root survives uninstall'
    $null = Run-Setup $upgrade
    Assert-Equal $custom (Get-ItemPropertyValue -LiteralPath $registry -Name WikiRoot) 'Reinstall reuses custom root'
    Assert-Equal $customBefore (Snapshot $custom) 'Reinstall preserves custom dataset'
    Run-Uninstall

    # Existing empty directory is seeded; both previous roots still exist unchanged.
    New-Item -ItemType Directory -Path $empty | Out-Null
    $null = Run-Setup $upgrade $empty
    Assert-Equal (Get-FileHash (Join-Path $wikiPayload 'source.json')).Hash (Get-FileHash (Join-Path $empty 'source.json')).Hash 'Empty root seeded'
    Assert-Equal $before (Snapshot $legacy) 'Legacy dataset still unchanged'
    Assert-Equal $customBefore (Snapshot $custom) 'Custom dataset still unchanged'
    Run-Uninstall
    Write-Host "PASS: installer upgrade, fresh/empty roots, custom reinstall and uninstall preservation. Fixtures: $root"
}
finally {
    # Only remove this test's unique registry registration. Keep fixture files/logs
    # for diagnosis, especially if the test failed; nothing real is touched.
    if (Test-Path -LiteralPath $registry) { Remove-Item -LiteralPath $registry -Recurse -Force }
}
