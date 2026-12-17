$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "..\bin\Debug\net10.0\ShopManager.Server.dll"
$fixture = Join-Path $PSScriptRoot "LegacyDbFixture\bin\Release\net10.0\LegacyDbFixture.dll"
$previousTestLicense = $env:SHOPMANAGER_TEST_LICENSE
$previousDataDirectory = $env:SHOPMANAGER_TEST_DATA_DIR
$testDataDirectory = Join-Path $env:RUNNER_TEMP ("ShopManager-Migration-" + [guid]::NewGuid().ToString("N"))
$env:SHOPMANAGER_TEST_DATA_DIR = $testDataDirectory
Remove-Item Env:SHOPMANAGER_TEST_LICENSE -ErrorAction SilentlyContinue
$process = $null
try {
    dotnet $fixture $testDataDirectory
    if ($LASTEXITCODE -ne 0) { throw "Legacy database fixture creation failed." }
    $process = Start-Process dotnet -ArgumentList @($project) -PassThru -WindowStyle Hidden
    $health = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try { $health = Invoke-RestMethod "http://127.0.0.1:8765/health"; break } catch {}
    }
    if (-not $health -or $health.service -ne "ShopManager") { throw "Health endpoint did not become ready." }

    $migratedSnapshot = Invoke-RestMethod -Uri "http://127.0.0.1:8765/local/snapshot"
    $legacyCustomer = $migratedSnapshot.customers | Where-Object { $_.id -eq 1 }
    $legacyItem = $migratedSnapshot.items | Where-Object { $_.id -eq 1 }
    $legacyJob = $migratedSnapshot.jobs | Where-Object { $_.id -eq 1 }
    if (-not $legacyCustomer -or $legacyCustomer.first_name -ne "Legacy" -or $legacyCustomer.last_name -ne "Customer") { throw "Legacy customer name migration failed." }
    if ($legacyCustomer.notes -ne "Keep this note" -or $legacyCustomer.address -ne "Legacy Street") { throw "Legacy customer data was not preserved." }
    if (-not $legacyItem -or $legacyItem.sku -ne "ITM-000001") { throw "Legacy item SKU migration failed." }
    if (-not $legacyJob -or $legacyJob.order_code -ne "SM-2023-000001" -or $legacyJob.notes -ne "Legacy job note") { throw "Legacy repair record migration failed." }

    $tokenPath = Join-Path $env:SHOPMANAGER_TEST_DATA_DIR "pairing_token.txt"
    if (-not (Test-Path $tokenPath)) { throw "Pairing token was not created." }
    $pairCode = (Get-Content $tokenPath -Raw).Trim()
    $paired = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/pair" -ContentType "application/json" -Body (@{ pairing_code=$pairCode; device_name="CI smoke test" } | ConvertTo-Json)
    $headers = @{ "X-ShopManager-Token" = $paired.device_token }

    $invalidSessionRejected = $false
    try {
        $invalidSession = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/license/session" -ContentType "application/json" -Body (@{ access_token="not-a-real-supabase-token" } | ConvertTo-Json)
        if (-not $invalidSession.canWrite) { $invalidSessionRejected = $true }
    } catch { $invalidSessionRejected = $true }
    if (-not $invalidSessionRejected) { throw "The license gate accepted an invalid account session." }

    $licenseBlocked = $false
    try {
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="customer"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); first_name="Blocked"; last_name="Write"; phone="0000000000" } | ConvertTo-Json) | Out-Null
    } catch {
        if ([int]$_.Exception.Response.StatusCode -eq 403) { $licenseBlocked = $true } else { throw }
    }
    if (-not $licenseBlocked) { throw "An unlicensed session was allowed to write." }

    $localLicenseBlocked = $false
    try {
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/operation" -ContentType "application/json" -Body (@{ kind="customer"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); first_name="Blocked"; last_name="Local"; phone="0000000000" } | ConvertTo-Json) | Out-Null
    } catch {
        if ([int]$_.Exception.Response.StatusCode -eq 403) { $localLicenseBlocked = $true } else { throw }
    }
    if (-not $localLicenseBlocked) { throw "The local master API allowed an unlicensed write." }

    $restoreLicenseBlocked = $false
    try {
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/backups/shopmanager-master-not-found.sqlite3/restore" | Out-Null
    } catch {
        if ([int]$_.Exception.Response.StatusCode -eq 403) { $restoreLicenseBlocked = $true } else { throw }
    }
    if (-not $restoreLicenseBlocked) { throw "Database restore was allowed without an active entitlement." }

    Stop-Process -Id $process.Id -Force
    $process = $null
    $env:SHOPMANAGER_TEST_LICENSE = "1"
    $process = Start-Process dotnet -ArgumentList @($project) -PassThru -WindowStyle Hidden
    $health = $null
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 1
        try { $health = Invoke-RestMethod "http://127.0.0.1:8765/health"; break } catch {}
    }
    if (-not $health -or $health.service -ne "ShopManager") { throw "Server did not restart for licensed API smoke tests." }
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/password/set" -ContentType "application/json" -Body (@{password="CI-password-123"} | ConvertTo-Json) | Out-Null
    $passwordGood = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/password/verify" -ContentType "application/json" -Body (@{password="CI-password-123"} | ConvertTo-Json)
    $passwordBad = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/password/verify" -ContentType "application/json" -Body (@{password="wrong-password"} | ConvertTo-Json)
    if (-not $passwordGood.valid -or $passwordBad.valid) { throw "PBKDF2 password verification failed." }
    $secondPair = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/pair" -ContentType "application/json" -Body (@{ pairing_code=$pairCode; device_name="CI revoked device" } | ConvertTo-Json)
    $deviceList = Invoke-RestMethod -Uri "http://127.0.0.1:8765/local/devices"
    if (-not ($deviceList.devices | Where-Object { $_.id -eq $secondPair.device_id })) { throw "Paired-device listing failed." }
    Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/devices/$($secondPair.device_id)/revoke" | Out-Null
    $revokedDeviceBlocked = $false
    try { Invoke-RestMethod -Uri "http://127.0.0.1:8765/snapshot" -Headers @{ "X-ShopManager-Token" = $secondPair.device_token } | Out-Null }
    catch { if ([int]$_.Exception.Response.StatusCode -eq 401) { $revokedDeviceBlocked = $true } else { throw } }
    if (-not $revokedDeviceBlocked) { throw "Revoked device retained access." }

    $customerRef = [guid]::NewGuid().ToString()
    $customer = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="customer"; ref=$customerRef; first_name="CI"; last_name="Tester"; phone="0000000000"; address="CI street"; notes="Customer note smoke" } | ConvertTo-Json)
    if (-not $customer.ok -or $customer.result.id -le 0) { throw "Customer operation failed." }
    $duplicateCustomer = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="customer"; ref=$customerRef; first_name="CI"; last_name="Tester"; phone="0000000000" } | ConvertTo-Json)
    if (-not $duplicateCustomer.ok -or $duplicateCustomer.result.id -ne $customer.result.id -or -not $duplicateCustomer.result.duplicate) { throw "Customer idempotency check failed." }

    $itemRef = [guid]::NewGuid().ToString()
    $item = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="item"; ref=$itemRef; sku=("CI-"+[guid]::NewGuid().ToString("N").Substring(0,8)); name="CI test part"; qty=2; cost=100; price=200 } | ConvertTo-Json)
    if (-not $item.ok -or $item.result.id -le 0) { throw "Item creation operation failed." }
    $stock = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="stock_receipt"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); item_id=$item.result.id; qty=3; reason="CI smoke test" } | ConvertTo-Json)
    if (-not $stock.ok -or $stock.result.received -ne 3) { throw "Stock receipt operation failed." }

    $jobRef = [guid]::NewGuid().ToString()
    $job = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="job"; ref=$jobRef; customer_id=$customer.result.id; device="CI test device"; reported="Smoke test"; power_state="روشن"; checks=@(); physical_conditions=@() } | ConvertTo-Json -Depth 5)
    if (-not $job.ok -or $job.result.id -le 0) { throw "Job creation operation failed." }
    $androidConsumeBlocked = $false
    try {
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body (@{ kind="consume"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; items=@(@{ item_id=$item.result.id; qty=1 }) } | ConvertTo-Json -Depth 5) | Out-Null
    } catch { if ([int]$_.Exception.Response.StatusCode -eq 400) { $androidConsumeBlocked = $true } else { throw } }
    if (-not $androidConsumeBlocked) { throw "Paired Android device was allowed to consume stock without master approval." }

    $intake = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/operation" -ContentType "application/json" -Body (@{ kind="job_intake"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; reported="Updated smoke test"; diagnosis="Test diagnosis"; estimate_parts=250; estimate_labor=500; power_state="روشن"; checks=@("صفحه نمایش"); physical_conditions=@("خط و خش") } | ConvertTo-Json -Depth 5)
    if (-not $intake.ok) { throw "Job intake update failed." }

    $consume = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/operation" -ContentType "application/json" -Body (@{ kind="consume"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; items=@(@{ item_id=$item.result.id; qty=2 }) } | ConvertTo-Json -Depth 5)
    if (-not $consume.ok) { throw "Inventory consumption failed." }

    $saveJob = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/operation" -ContentType "application/json" -Body (@{ kind="job_save"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; labor=500; discount=0; paid=150; status="در حال تعمیر" } | ConvertTo-Json)
    if (-not $saveJob.ok -or $saveJob.result.total -ne 900) { throw "Job financial save failed." }

    foreach ($operation in @(
        @{ kind="job_status"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; status="در حال تعمیر" },
        @{ kind="job_payment"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); job_id=$job.result.id; paid=150000 }
    )) {
        $result = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/operation" -Headers $headers -ContentType "application/json" -Body ($operation | ConvertTo-Json)
        if (-not $result.ok) { throw "Job update operation failed: $($operation.kind)" }
    }

    $snapshot = Invoke-RestMethod -Uri "http://127.0.0.1:8765/snapshot" -Headers $headers
    $snapshotCustomer = $snapshot.customers | Where-Object { $_.client_ref -eq $customerRef }
    if (-not $snapshotCustomer) { throw "Customer missing from snapshot." }
    if ($snapshotCustomer.address -ne "CI street" -or $snapshotCustomer.notes -ne "Customer note smoke") { throw "Customer optional fields were not preserved." }
    if (-not ($snapshot.jobs | Where-Object { $_.id -eq $job.result.id })) { throw "Job missing from snapshot." }
    $backup = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/backups"
    if ($backup.integrity -ne "ok" -or $backup.size_bytes -le 0) { throw "Verified database backup failed." }
    $backupList = Invoke-RestMethod -Uri "http://127.0.0.1:8765/backups" -Headers $headers
    if (-not ($backupList.backups | Where-Object { $_.filename -eq $backup.filename })) { throw "Backup listing failed." }

    $extraSku = "RESTORE-" + [guid]::NewGuid().ToString("N").Substring(0,8)
    $extraItem = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/operation" -ContentType "application/json" -Body (@{ kind="item"; ref=[guid]::NewGuid().ToString(); operation_id=[guid]::NewGuid().ToString(); sku=$extraSku; name="Restore verification item"; qty=1; cost=1; price=2 } | ConvertTo-Json)
    if (-not $extraItem.ok) { throw "Restore verification setup failed." }
    $restored = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/local/backups/$($backup.filename)/restore"
    if ($restored.integrity -ne "ok" -or $restored.safety_backup -eq $backup.filename) { throw "Verified database restore failed." }
    $afterRestore = Invoke-RestMethod -Uri "http://127.0.0.1:8765/local/snapshot"
    if ($afterRestore.items | Where-Object { $_.sku -eq $extraSku }) { throw "Restore did not revert the post-backup item." }
    $restoredLegacyCustomer = $afterRestore.customers | Where-Object { $_.id -eq 1 }
    $restoredLegacyItem = $afterRestore.items | Where-Object { $_.id -eq 1 }
    $restoredLegacyJob = $afterRestore.jobs | Where-Object { $_.id -eq 1 }
    if (-not $restoredLegacyCustomer -or $restoredLegacyCustomer.notes -ne "Keep this note") { throw "Restore lost migrated customer data." }
    if (-not $restoredLegacyItem -or $restoredLegacyItem.sku -ne "ITM-000001") { throw "Restore lost migrated inventory data." }
    if (-not $restoredLegacyJob -or $restoredLegacyJob.order_code -ne "SM-2023-000001") { throw "Restore lost migrated repair data." }
    Write-Host "Runtime API smoke test passed: pairing, password hashing, device listing/revocation, customer, idempotency, item, stock receipt, job intake, Android stock-consumption restriction, inventory consumption, job totals, status, payment, snapshot, verified backup and restore."
}
finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
    if ($null -eq $previousTestLicense) { Remove-Item Env:SHOPMANAGER_TEST_LICENSE -ErrorAction SilentlyContinue }
    else { $env:SHOPMANAGER_TEST_LICENSE = $previousTestLicense }
    if ($null -eq $previousDataDirectory) { Remove-Item Env:SHOPMANAGER_TEST_DATA_DIR -ErrorAction SilentlyContinue }
    else { $env:SHOPMANAGER_TEST_DATA_DIR = $previousDataDirectory }
    if (Test-Path $testDataDirectory) { Remove-Item $testDataDirectory -Recurse -Force }
}
