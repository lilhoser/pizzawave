function Get-PizzaWaveHostKeyPins([string]$LookupName, [string]$KnownHostsFiles) {
    $keygen = (Get-Command ssh-keygen -CommandType Application -ErrorAction Stop).Path
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        # ssh -G prints Windows paths without quotes, including paths with spaces.
        foreach ($file in $KnownHostsFiles -split '\s+(?=~[/\\]|[A-Za-z]:[/\\]|[/\\]|__PROGRAMDATA__[/\\])') {
            $path = $file.Replace('__PROGRAMDATA__', $env:ProgramData)
            if ($path -match '^~[/\\]') { $path = Join-Path $HOME $path.Substring(2) }
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }

            $keys = & $keygen -F $LookupName -f $path
            if ($LASTEXITCODE -notin @(0, 1)) { throw "Unable to inspect trusted host keys in '$path'." }
            foreach ($key in $keys) {
                if (!$key -or $key.StartsWith('#')) { continue }
                if ($key.StartsWith('@')) { throw "Marked known-host entries for '$LookupName' require explicit trust review." }
                $fields = $key -split '\s+', 4
                if ($fields.Count -lt 3) { throw "Invalid trusted host-key entry for '$LookupName'." }
                $blob = [Convert]::FromBase64String($fields[2])
                'SHA256:' + [Convert]::ToBase64String($sha256.ComputeHash($blob)).TrimEnd('=')
            }
        }
    }
    finally { $sha256.Dispose() }
}

function Get-PizzaWaveSshTransport([string]$Target, [string]$SshKey) {
    $ssh = (Get-Command ssh -CommandType Application -ErrorAction Stop).Path
    $nativeArgs = @('-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes')
    if ($SshKey) { $nativeArgs += @('-i', $SshKey, '-o', 'IdentitiesOnly=yes') }

    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        $resolved = & $ssh -T -G -- $Target
        if ($LASTEXITCODE -ne 0) { throw "Unable to resolve SSH settings for '$Target'." }
        $agent = ($resolved -cmatch '^identityagent ' | Select-Object -First 1) -replace '^identityagent ', ''
        if ($agent -match '(^|[/\\])pageant([.-]|$)' -and (!$SshKey -or $SshKey -match '\.pub$')) {
            return Get-PizzaWavePageantTransport $Target $SshKey $resolved
        }
    }

    return @{
        Shell = $ssh; ShellArgs = $nativeArgs; Host = $Target
        Copy = (Get-Command scp -CommandType Application -ErrorAction Stop).Path
        CopyArgs = $nativeArgs; CopyHost = $Target
    }
}

function Get-PizzaWavePageantTransport([string]$Target, [string]$SshKey, [string[]]$Resolved) {
    $settings = @{}
    foreach ($line in $Resolved) {
        $name, $value = $line -split ' ', 2
        if (!$settings.ContainsKey($name)) { $settings[$name] = $value }
    }
    foreach ($option in @('proxycommand', 'proxyjump', 'revokedhostkeys')) {
        if ($settings[$option] -and $settings[$option] -ne 'none') {
            throw "Pageant transport for '$Target' cannot apply OpenSSH setting '$option'."
        }
    }

    $server = $settings['hostname']
    $port = [int]$settings['port']
    $user = $settings['user']
    $lookup = $settings['hostkeyalias']
    if (!$lookup) { $lookup = if ($port -eq 22) { $server } else { "[${server}]:$port" } }
    $pins = @(Get-PizzaWaveHostKeyPins $lookup $settings['userknownhostsfile']; Get-PizzaWaveHostKeyPins $lookup $settings['globalknownhostsfile']) | Select-Object -Unique
    if (!$pins) { throw "No existing trusted host key for '$lookup'." }

    $commonArgs = @('-batch', '-agent', '-P', "$port", '-l', $user)
    foreach ($pin in $pins) { $commonArgs += @('-hostkey', $pin) }
    $identity = if ($SshKey) { $SshKey } else { $settings['identityfile'] }
    if ($identity -match '\.pub$') {
        if ($identity -match '^~[/\\]') { $identity = Join-Path $HOME $identity.Substring(2) }
        $commonArgs += @('-i', $identity)
    }

    $plink = Get-Command plink.exe -CommandType Application -ErrorAction SilentlyContinue
    $pscp = Get-Command pscp.exe -CommandType Application -ErrorAction SilentlyContinue
    $putty = Join-Path $env:ProgramFiles 'PuTTY'
    $shell = if ($plink) { $plink.Path } else { Join-Path $putty 'plink.exe' }
    $copy = if ($pscp) { $pscp.Path } else { Join-Path $putty 'pscp.exe' }
    if (!(Test-Path -LiteralPath $shell -PathType Leaf) -or !(Test-Path -LiteralPath $copy -PathType Leaf)) {
        throw 'PuTTY Plink and PSCP are required for attended Windows Pageant deployments.'
    }

    return @{
        Shell = $shell; ShellArgs = $commonArgs + '-a'; Host = $server
        Copy = $copy; CopyArgs = $commonArgs
        CopyHost = $(if ($server.Contains(':')) { "[$server]" } else { $server })
    }
}
