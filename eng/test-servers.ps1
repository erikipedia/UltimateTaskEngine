<#
.SYNOPSIS
Tests the tasks that use servers (databases, SFTP, mail) against real servers in Docker.

.DESCRIPTION
Starts a new container per server, runs the tests, and removes the containers again. Only this computer can reach
them, and their password is random (MongoDB has no login). Existing containers and servers aren't touched.

The first run downloads the images, which takes several GB.

.PARAMETER Server
The servers to test.

.PARAMETER AcceptSqlServerLicense
SQL Server only starts if you accept its license: https://go.microsoft.com/fwlink/?linkid=857698.
Without this, it's left out.

.EXAMPLE
./eng/test-servers.ps1 -Server Postgres, MySql
#>
param(
    [ValidateSet('SqlServer', 'Postgres', 'MySql', 'Oracle', 'MongoDb', 'MongoDbStandalone', 'Sftp', 'Mail')]
    [string[]]$Server = @('SqlServer', 'Postgres', 'MySql', 'Oracle', 'MongoDb', 'MongoDbStandalone', 'Sftp', 'Mail'),
    [switch]$AcceptSqlServerLicense
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# Meets the rules of all four for length and kinds of characters.
$password = 'Aa1' + [guid]::NewGuid().ToString('N').Substring(0, 20)
$definitions = @{
    SqlServer = @{
        Image = 'mcr.microsoft.com/mssql/server:2022-latest'; Port = 1433
        Settings = @{ ACCEPT_EULA = 'Y'; MSSQL_PID = 'Developer'; MSSQL_SA_PASSWORD = $password }
        Connection = "Server=127.0.0.1,{0};User Id=sa;Password=$password;TrustServerCertificate=true;Connect Timeout=5"
    }
    Postgres = @{
        Image = 'postgres:17-alpine'; Port = 5432
        Settings = @{ POSTGRES_PASSWORD = $password }
        Connection = "Host=127.0.0.1;Port={0};Username=postgres;Password=$password;Timeout=5"
    }
    MySql = @{
        Image = 'mysql:8.4'; Port = 3306
        Settings = @{ MYSQL_ROOT_PASSWORD = $password; MYSQL_DATABASE = 'test' }
        Connection = "Server=127.0.0.1;Port={0};User ID=root;Password=$password;Database=test;Connection Timeout=5"
    }
    Oracle = @{
        Image = 'container-registry.oracle.com/database/free:latest-lite'; Port = 1521
        Settings = @{ ORACLE_PWD = $password }
        Connection = "Data Source=127.0.0.1:{0}/FREEPDB1;User Id=system;Password=$password;Connection Timeout=5"
    }

    # Without a login, which a replica set would need a key file for. Like the others, only this computer can reach it.
    # A replica set of one server, because writes need transactions.
    MongoDb = @{
        Image = 'mongo:8.0'; Port = 27017; Settings = @{}; Arguments = @('--replSet', 'rs0', '--bind_ip_all')
        Initialize = "try { rs.status().ok } catch (e) { rs.initiate().ok }"
        Connection = 'mongodb://127.0.0.1:{0}/?directConnection=true&serverSelectionTimeoutMS=5000'
    }

    # To check that writes refuse a server that can't do transactions.
    MongoDbStandalone = @{
        Image = 'mongo:8.0'; Port = 27017; Settings = @{}
        Connection = 'mongodb://127.0.0.1:{0}/?directConnection=true&serverSelectionTimeoutMS=5000'
    }

    # The tests check the server's host key, as a real setup would, so the script reads it once the server has made it.
    Sftp = @{
        Image = 'atmoz/sftp:alpine'; Port = 22
        Settings = @{ SFTP_USERS = "test:${password}:::upload" }
        HostKey = '/etc/ssh/ssh_host_ed25519_key.pub'
        Connection = "Host=127.0.0.1;Port={0};Username=test;Password=$password;Fingerprint={1}"
    }

    # SMTP and IMAP without encryption, which the tests allow because only this computer can reach them.
    Mail = @{
        Image = 'greenmail/standalone:2.1.18'; Port = 3025; MorePorts = @(3143)
        Settings = @{ GREENMAIL_OPTS = "-Dgreenmail.setup.test.smtp -Dgreenmail.setup.test.imap -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.users=test:$password@example.com" }
        Connection = "Host=127.0.0.1;Smtp={0};Imap={1};Username=test;Password=$password;Address=test@example.com"
    }
}

if ($Server -contains 'SqlServer' -and -not $AcceptSqlServerLicense) {
    Write-Warning 'SQL Server is left out. To test it, read its license and add -AcceptSqlServerLicense.'
    $Server = @($Server | Where-Object { $_ -ne 'SqlServer' })
}

# With a time limit, because this waits forever if Docker Desktop is stuck while starting.
$check = [Diagnostics.Process]::Start([Diagnostics.ProcessStartInfo]@{
    FileName = 'docker'; Arguments = 'version --format {{.Server.Version}}'; RedirectStandardOutput = $true; RedirectStandardError = $true
})
if (-not $check.WaitForExit(20000)) { $check.Kill(); throw 'Docker does not answer. Is Docker Desktop showing an error?' }
if ($check.ExitCode -ne 0) { throw 'Docker is not running.' }

$containers = @()
$variables = @()
$exitCode = 1
try {
    foreach ($name in $Server) {
        $definition = $definitions[$name]
        $container = "ute-test-$($name.ToLowerInvariant())-$([guid]::NewGuid().ToString('N').Substring(0, 8))"

        # Through the environment, so that the password isn't on a command line.
        $settings = foreach ($setting in $definition.Settings.GetEnumerator()) {
            Set-Item "env:$($setting.Key)" $setting.Value
            $variables += $setting.Key
            '--env', $setting.Key
        }

        Write-Host "Starting $name ($($definition.Image))"
        $containers += $container
        $arguments = @($definition.Arguments | Where-Object { $_ })
        $ports = @($definition.Port) + @($definition.MorePorts | Where-Object { $_ })
        $publish = foreach ($port in $ports) { '--publish', "127.0.0.1::$port" }
        docker run --detach --name $container @publish @settings $definition.Image @arguments | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "$name did not start." }
        if ($definition.Initialize) {
            $deadline = (Get-Date).AddMinutes(2)
            while ((docker exec $container mongosh --quiet --eval $definition.Initialize 2>$null) -ne '1') {
                if ((Get-Date) -gt $deadline) { throw "$name did not become ready." }
                Start-Sleep -Seconds 1
            }
        }
        $values = @(foreach ($port in $ports) { (docker port $container $port | Select-Object -First 1).Split(':')[-1] })
        if ($definition.HostKey) {
            $deadline = (Get-Date).AddMinutes(2)
            while (-not ($key = docker exec $container ssh-keygen -lf $definition.HostKey 2>$null)) {
                if ((Get-Date) -gt $deadline) { throw "$name did not make a host key." }
                Start-Sleep -Seconds 1
            }
            $values += ($key -split ' ')[1]
        }
        $variable = "UTE_TEST_$($name.ToUpperInvariant())"
        Set-Item "env:$variable" ($definition.Connection -f $values)
        $variables += $variable
    }

    # The tests wait until each server is ready.
    dotnet test "$PSScriptRoot/../tests/UltimateTaskEngine.ServerTests"
    $exitCode = $LASTEXITCODE
}
finally {
    foreach ($container in $containers) { docker rm --force --volumes $container *> $null }
    foreach ($variable in $variables) { Remove-Item "env:$variable" -ErrorAction SilentlyContinue }
}

exit $exitCode
