# Hash the external scripts actually published with pizzad. Files inside the
# project, including the project file itself, are covered by Get-TreeHash.
function Get-PizzaWavePublishedScriptFingerprint([string]$ProjectPath) {
    $projectDirectory = [System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($ProjectPath))
    [xml]$project = [System.IO.File]::ReadAllText($ProjectPath)
    $inputs = [System.Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)

    foreach ($item in $project.SelectNodes('/Project/ItemGroup/Content[@Include]')) {
        $include = $item.GetAttribute('Include').Replace('\', '/')
        if (-not $include.StartsWith('../scripts/', [StringComparison]::Ordinal) -or
            -not $item.CopyToPublishDirectory -or $item.CopyToPublishDirectory -eq 'Never') {
            continue
        }

        # The project uses explicit filenames and nonrecursive leaf globs.
        $prefix = $include.Substring(0, $include.LastIndexOf('/') + 1)
        $pattern = $include.Substring($prefix.Length)
        $directory = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($projectDirectory, $prefix))
        $files = [System.IO.Directory]::GetFiles($directory, $pattern)
        if ($files.Length -eq 0) { throw "Missing published input: $include" }
        foreach ($file in $files) {
            $name = $prefix.Substring(3) + [System.IO.Path]::GetFileName($file)
            $inputs[$name] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }

    if ($inputs.Count -eq 0) { throw "No external published scripts found in $ProjectPath" }
    $result = [System.Text.StringBuilder]::new()
    foreach ($entry in $inputs.GetEnumerator()) {
        [void]$result.Append($entry.Key).Append("`t").Append($entry.Value).Append("`n")
    }
    return $result.ToString()
}
