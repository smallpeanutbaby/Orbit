# 在 Windows 上用当前身份创建独占的 SQL Server Express LocalDB 实例。
# 先在仓库根目录构建 Release。脚本仅使用本次创建的空库，并在退出时释放实例。
#Requires -Version 7.0
$ErrorActionPreference = 'Stop'
$instance = 'Orbit_' + [guid]::NewGuid().ToString('N')
$server = "(localdb)\$instance"

function Resolve-OrbitSqlTool([string] $Name, [string] $Location) {
    # 优先使用 SQL Server 随附的 ODBC 版本，同名的其他实现可能不支持 LocalDB。
    $file = Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server\$Location\$Name" -File -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1
    if ($file) { return $file.FullName }
    $command = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }
    throw "Missing $Name. Install SQL Server Express LocalDB and the ODBC command line utilities."
}

function Invoke-OrbitSuite([string] $Name) {
    Write-Host "Running tests/$Name.py"
    & python -B "$PSScriptRoot/$Name.py"
    if ($LASTEXITCODE -ne 0) { throw "tests/$Name.py failed with exit code $LASTEXITCODE" }
}

$localdb = Resolve-OrbitSqlTool 'SqlLocalDB.exe' '*\Tools\Binn'
$sqlcmd = Resolve-OrbitSqlTool 'SQLCMD.EXE' 'Client SDK\ODBC\*\Tools\Binn'
$dsn = "Server=$server;Database=$instance;Integrated Security=true;Encrypt=true;TrustServerCertificate=true"
$previous = @{}
$created = $false
$databaseCreated = $false
try {
    # 移除已有的外部测试数据库设置，避免本地重跑时误写其他实例。
    foreach ($key in @('ORBIT_TEST_PROVIDER', 'ORBIT_TEST_CONNECTION_STRING', 'ORBIT_TEST_FRESH_POSTGRES',
                       'ORBIT_TEST_FRESH_MYSQL', 'ORBIT_TEST_FRESH_SQLSERVER', 'PYTHONUTF8', 'PYTHONIOENCODING')) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $null)
    }
    $env:PYTHONUTF8 = '1'
    $env:PYTHONIOENCODING = 'utf-8'
    & $localdb create $instance
    if ($LASTEXITCODE -ne 0) { throw 'LocalDB create failed' }
    $created = $true
    & $localdb start $instance
    if ($LASTEXITCODE -ne 0) { throw 'LocalDB start failed' }
    & $sqlcmd -S $server -E -C -b -l 30 -d master -Q "CREATE DATABASE [$instance]"
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create empty database for SQL Server verification' }
    $databaseCreated = $true

    # portable 先从临时 SQLite 迁入空库并执行提升。后续各套件复用这个数据库，分别隔离测试集群。
    $env:ORBIT_TEST_FRESH_SQLSERVER = $dsn
    Invoke-OrbitSuite 'portable'
    Remove-Item Env:ORBIT_TEST_FRESH_SQLSERVER
    $env:ORBIT_TEST_PROVIDER = 'SqlServer'
    $env:ORBIT_TEST_CONNECTION_STRING = $dsn
    foreach ($suite in @('cluster', 'identity', 'releases', 'operations', 'quota', 'applications', 'streams')) {
        Invoke-OrbitSuite $suite
    }
} finally {
    foreach ($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key])
    }
    # 只清理本次成功创建的随机数据库和实例，避免遗留 mdf 文件影响同机下次测试。
    try {
        if ($databaseCreated) {
            for ($attempt = 1; $attempt -le 3; $attempt++) {
                & $sqlcmd -S $server -E -C -b -l 30 -d master -Q "DROP DATABASE IF EXISTS [$instance]"
                if ($LASTEXITCODE -eq 0) { break }
                if ($attempt -lt 3) { Start-Sleep -Seconds 1 }
                else { Write-Warning "Cannot remove LocalDB test database $instance" }
            }
        }
    } finally {
        if ($created) {
            & $localdb stop $instance -i
            & $localdb delete $instance
            if ($LASTEXITCODE -ne 0) { throw "Unable to remove temporary instance $instance" }
        }
    }
}
