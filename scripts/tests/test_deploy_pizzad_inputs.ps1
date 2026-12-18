# Run directly with pwsh. Never invokes a deploy, build or SSH client.
$ErrorActionPreference = 'Stop'
$scripts = Split-Path -Parent $PSScriptRoot
. (Join-Path $scripts 'pizzawave_deploy_inputs.ps1')

$project = Join-Path (Split-Path -Parent $scripts) 'pizzad/pizzad.csproj'
$real = Get-PizzaWavePublishedScriptFingerprint $project
foreach ($path in 'setup-lmstudio.sh', 'setup_trunk_recorder.sh', 'prepare_trunk_recorder_source.sh',
    'native-dependencies.lock', 'patches/trunk-recorder-started-from-update.patch') {
    $hash = (Get-FileHash -LiteralPath (Join-Path $scripts $path) -Algorithm SHA256).Hash.ToLowerInvariant()
    if (-not $real.Contains("scripts/$path`t$hash`n")) { throw "Missing packaged input $path" }
}

$temp = [System.IO.Path]::GetTempPath()
$root = Join-Path $temp ("pw inputs [test] " + [guid]::NewGuid().ToString('N'))
try {
    $project = Join-Path $root 'app/app.csproj'
    $helper = Join-Path $root 'scripts/helper.sh'
    $patch = Join-Path $root 'scripts/patches/test.patch'
    [void][System.IO.Directory]::CreateDirectory((Split-Path -Parent $project))
    [void][System.IO.Directory]::CreateDirectory((Split-Path -Parent $patch))
    [System.IO.File]::WriteAllText($project, @'
<Project>
  <ItemGroup>
    <Content Include="..\scripts\patches\*.patch"><CopyToPublishDirectory>Always</CopyToPublishDirectory></Content>
    <Content Include="../scripts/helper.sh"><CopyToPublishDirectory>PreserveNewest</CopyToPublishDirectory></Content>
    <Content Include="..\scripts\skipped.sh"><CopyToPublishDirectory>Never</CopyToPublishDirectory></Content>
    <Content Include="scripts\**\*"><CopyToPublishDirectory>Always</CopyToPublishDirectory></Content>
  </ItemGroup>
</Project>
'@)
    [System.IO.File]::WriteAllText($helper, 'a')
    [System.IO.File]::WriteAllText($patch, 'b')
    $initial = Get-PizzaWavePublishedScriptFingerprint $project
    [System.IO.File]::WriteAllText((Join-Path $root 'scripts/other.sh'), 'ignored')
    if ((Get-PizzaWavePublishedScriptFingerprint $project) -cne $initial) { throw 'Unpublished input affected hash' }
    foreach ($file in $helper, $patch) {
        $before = Get-PizzaWavePublishedScriptFingerprint $project
        [System.IO.File]::AppendAllText($file, 'changed')
        if ((Get-PizzaWavePublishedScriptFingerprint $project) -ceq $before) { throw "Missed changed $file" }
    }
    foreach ($file in $patch, $helper) {
        [System.IO.File]::Move($file, "$file.saved")
        $rejected = $false
        try { $null = Get-PizzaWavePublishedScriptFingerprint $project }
        catch { $rejected = $_.Exception.Message.StartsWith('Missing published input:') }
        if (-not $rejected) { throw "Missed absent $file" }
        [System.IO.File]::Move("$file.saved", $file)
    }
    Write-Output 'PASS published script fingerprints'
}
finally {
    if ([System.IO.Path]::GetDirectoryName($root) -eq $temp.TrimEnd('\', '/') -and
        [System.IO.Directory]::Exists($root)) {
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
