# SandForge SDK v1. Fixed guest-only implementation; packages supply data, never script blocks.
function Invoke-SdkCollectorPhase([string]$phase, [string]$outputRoot, [object[]]$extensions) {
    foreach ($extension in $extensions) {
        $manifest = $extension.manifest
        if ($manifest.phase -ne 'both' -and $manifest.phase -ne $phase) { continue }
        $items = New-Object 'System.Collections.Generic.List[object]'
        $errorCode = $null
        $job = $null
        try {
            $manifestJson = ConvertTo-Json -InputObject $manifest -Depth 8 -Compress
            $job = Start-Job -ArgumentList $manifestJson -ScriptBlock {
                param([string]$manifestJson)
                $ErrorActionPreference = 'Stop'
                $m = ConvertFrom-Json $manifestJson
                $remaining = [int]$m.maximumItems
                foreach ($step in $m.steps) {
                    try {
                        # No dynamic invocation, parameters, paths, file, env, or network reads.
                        $rows = @(switch -CaseSensitive ($step.type) {
                            'system-info' {
                                $os = Get-CimInstance -ClassName Win32_OperatingSystem
                                [ordered]@{ stepId=$step.id; version=[string]$os.Version; build=[string]$os.BuildNumber; architecture=[string]$os.OSArchitecture }
                            }
                            'process-summary' {
                                Get-Process | Select-Object -First ($remaining + 1) | ForEach-Object {
                                    [ordered]@{ stepId=$step.id; processId=[int]$_.Id; name=[string]$_.ProcessName }
                                }
                            }
                            'service-summary' {
                                Get-Service | Select-Object -First ($remaining + 1) | ForEach-Object {
                                    [ordered]@{ stepId=$step.id; name=[string]$_.Name; status=[string]$_.Status }
                                }
                            }
                            default { throw 'STEP_FAILED' }
                        })
                        foreach ($row in $rows) {
                            if ($remaining -le 0) { '!QUOTA_EXCEEDED'; break }
                            ConvertTo-Json -InputObject $row -Depth 4 -Compress
                            $remaining--
                        }
                    } catch { '!STEP_FAILED' }
                }
            }
            $finished = Wait-Job -Job $job -Timeout ([int]$manifest.timeoutSeconds)
            if ($null -eq $finished) { $errorCode = 'TIMEOUT' }
            elseif ($job.State -ne 'Completed') { $errorCode = 'STEP_FAILED' }
            # Receive already produced rows even when a later step timed out.
            foreach ($line in @(Receive-Job -Job $job -ErrorAction SilentlyContinue)) {
                if ($line -eq '!STEP_FAILED') {
                    if ($errorCode -ne 'TIMEOUT') { $errorCode = 'STEP_FAILED' }
                } elseif ($line -eq '!QUOTA_EXCEEDED') {
                    if ($null -eq $errorCode) { $errorCode = 'QUOTA_EXCEEDED' }
                } elseif ($items.Count -lt [int]$manifest.maximumItems) {
                    $items.Add((ConvertFrom-Json ([string]$line)))
                } elseif ($null -eq $errorCode) { $errorCode = 'QUOTA_EXCEEDED' }
            }
        } catch {
            if ($null -eq $errorCode) { $errorCode = 'STEP_FAILED' }
        } finally {
            if ($null -ne $job) { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue }
        }
        try {
            $encoding = New-Object System.Text.UTF8Encoding($false)
            do {
                $payload = $encoding.GetBytes((ConvertTo-Json -InputObject @($items.ToArray()) -Depth 8 -Compress))
                if ($payload.Length -le [int]$manifest.maximumBytes) { break }
                if ($null -eq $errorCode) { $errorCode = 'QUOTA_EXCEEDED' }
                $items.RemoveAt($items.Count - 1)
            } while ($true)
            $hasher = [Security.Cryptography.SHA256]::Create()
            try { $hash = [BitConverter]::ToString($hasher.ComputeHash($payload)).Replace('-', '') }
            finally { $hasher.Dispose() }
            $status = if ($null -eq $errorCode) { 'completed' } elseif ($items.Count -gt 0) { 'partial' } else { 'failed' }
            $result = [ordered]@{
                schemaVersion=1; collectorId=$manifest.id; collectorVersion=$manifest.version
                manifestSha256=$extension.manifestSha256; phase=$phase; status=$status; errorCode=$errorCode
                itemCount=$items.Count; files=@([ordered]@{path='items.json'; size=$payload.Length; sha256=$hash})
            }
            $root = Join-Path (Join-Path (Join-Path $outputRoot '.sandforge\sdk') $manifest.id) $phase
            New-Item -ItemType Directory -Force -Path $root | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $root 'items.json'), $payload)
            # Metadata is committed last. Interrupted writes are never accepted by host validation.
            [IO.File]::WriteAllText((Join-Path $root 'result.tmp'), (ConvertTo-Json -InputObject $result -Depth 8 -Compress), $encoding)
            Move-Item -LiteralPath (Join-Path $root 'result.tmp') -Destination (Join-Path $root 'result.json') -Force
        } catch {
            # Missing/malformed result is a host-side collector failure, not a target failure.
        }
    }
}
