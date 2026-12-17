$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "..\dotnet\ShopManager.Server\bin\Release\net10.0\ShopManager.Server.dll"
$process = Start-Process dotnet -ArgumentList @($project) -PassThru -WindowStyle Hidden
try {
    $health = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try { $health = Invoke-RestMethod "http://127.0.0.1:8765/health"; break } catch {}
    }
    if (-not $health -or $health.service -ne "ShopManager") { throw "Health endpoint did not become ready." }

    $tokenPath = Join-Path $env:APPDATA "ShopManager\pairing_token.txt"
    if (-not (Test-Path $tokenPath)) { throw "Pairing token was not created." }
    $pairCode = (Get-Content $tokenPath -Raw).Trim()
    $paired = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/pair" -ContentType "application/json" -Body (@{ pairing_code=$pairCode; device_name="CI smoke test" } | ConvertTo-Json)
    $headers = @{ "X-ShopManager-Token" = $paired.device_token }

    $customerRef = [guid]::NewGuid().ToString()
    $customer = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="customer"; ref=$customerRef; first_name="CI"; last_name="Tester"; phone="0000000000" } | ConvertTo-Json)
    if (-not $customer.ok -or $customer.result.id -le 0) { throw "Customer operation failed." }

    $jobRef = [guid]::NewGuid().ToString()
    $job = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="job"; ref=$jobRef; customer_id=$customer.result.id; device="CI test device"; reported="Smoke test"; power_state="روشن"; checks=@(); physical_conditions=@() } | ConvertTo-Json -Depth 5)
    if (-not $job.ok -or $job.result.id -le 0) { throw "Job creation operation failed." }

    foreach ($operation in @(
        @{ kind="job_status"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; status="در حال تعمیر" },
        @{ kind="job_payment"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; paid=150000 }
    )) {
        $result = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body ($operation | ConvertTo-Json)
        if (-not $result.ok) { throw "Job update operation failed: $($operation.kind)" }
    }

    $snapshot = Invoke-RestMethod -Uri "http://127.0.0.1:8765/snapshot" -Headers $headers
    if (-not ($snapshot.customers | Where-Object { $_.client_ref -eq $customerRef })) { throw "Customer missing from snapshot." }
    if (-not ($snapshot.jobs | Where-Object { $_.id -eq $job.result.id })) { throw "Job missing from snapshot." }
    Write-Host "Runtime API smoke test passed: pairing, customer, job, status, payment, snapshot."
}
finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
}
