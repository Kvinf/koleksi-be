# Loads .env (gitignored) into this process's environment, then runs the API the same
# way "dotnet run" would. .NET has no built-in .env support, so this replaces typing
# every KOLEKSI env var override by hand on each launch.
param([switch]$NoBiteship)

$envFile = Join-Path $PSScriptRoot ".env"
if (-not (Test-Path $envFile)) {
    Write-Error "No .env file at $envFile"
    exit 1
}

Get-Content $envFile | ForEach-Object {
    $line = $_.Trim()
    if ($line -eq "" -or $line.StartsWith("#")) { return }
    $eq = $line.IndexOf("=")
    if ($eq -lt 0) { return }
    $name = $line.Substring(0, $eq).Trim()
    $value = $line.Substring($eq + 1).Trim()
    Set-Item -Path "env:$name" -Value $value
}

# Courier booking: use Biteship's SANDBOX (a biteship_test. key) instead of the local stand-in, so a shipped order
# really appears in the Biteship dashboard (testing mode). The keys are read from the dev stage's SSM parameters
# straight into this process's environment: never printed, never written to disk. Pass -NoBiteship to use the
# local stand-in instead (offline work). Biteship cannot reach localhost, so delivery status is not pushed to
# this machine; booking, waybill and tracking-by-API work.
if (-not $NoBiteship) {
    $apiKey = aws ssm get-parameter --name /koleksi/dev/biteship-api-key --with-decryption --query Parameter.Value --output text
    $webhookKey = aws ssm get-parameter --name /koleksi/dev/biteship-webhook-key --with-decryption --query Parameter.Value --output text
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($apiKey) -or [string]::IsNullOrWhiteSpace($webhookKey)) {
        Write-Error "Could not read the Biteship SSM parameters. Run aws configure, or start with -NoBiteship."
        exit 1
    }
    if (-not $apiKey.StartsWith("biteship_test.")) {
        Write-Error "The dev Biteship key is not a biteship_test. key. Refusing to book real couriers from a laptop."
        exit 1
    }
    $env:KOLEKSI__DELIVERY__PROVIDER = "biteship"
    $env:KOLEKSI__DELIVERY__BASEURL = "https://api.biteship.com"
    $env:KOLEKSI__DELIVERY__APIKEY = $apiKey
    $env:KOLEKSI__DELIVERY__WEBHOOKKEY = $webhookKey
    Write-Host "Courier booking: Biteship sandbox."
}
else {
    Write-Host "Courier booking: local stand-in."
}

dotnet run --no-launch-profile --project (Join-Path $PSScriptRoot "src/Koleksi.Api")
