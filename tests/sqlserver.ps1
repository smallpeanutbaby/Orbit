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

# 清理步骤相互独立。命令无法启动或返回非零时都记录原因，继续释放其余资源。
function Invoke-OrbitCleanupStep([string] $Name, [scriptblock] $Command, [int] $Attempts = 1) {
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            & $Command
            if ($LASTEXITCODE -eq 0) { return }
            throw "exit code $LASTEXITCODE"
        } catch {
            if ($attempt -lt $Attempts) { Start-Sleep -Seconds 1 }
            else { $cleanupErrors.Add("${Name}: $_") }
        }
    }
}

$localdb = Resolve-OrbitSqlTool 'SqlLocalDB.exe' '*\Tools\Binn'
$sqlcmd = Resolve-OrbitSqlTool 'SQLCMD.EXE' 'Client SDK\ODBC\*\Tools\Binn'
$dsn = "Server=$server;Database=$instance;Integrated Security=true;Encrypt=true;TrustServerCertificate=true"
$previous = @{}
$created = $false
$databaseCreated = $false
$verified = $false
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
    & $sqlcmd -S $server -E -C -b -l 30 -d master -Q "CREATE DATABASE [$instance]; ALTER DATABASE [$instance] SET ALLOW_SNAPSHOT_ISOLATION ON"
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create empty database for SQL Server verification' }
    $databaseCreated = $true

    # portable 先从临时 SQLite 迁入空库并执行提升。后续各套件复用这个数据库，分别隔离测试集群。
    $env:ORBIT_TEST_FRESH_SQLSERVER = $dsn
    Invoke-OrbitSuite 'portable'
    Remove-Item Env:ORBIT_TEST_FRESH_SQLSERVER
    $env:ORBIT_TEST_PROVIDER = 'SqlServer'
    $env:ORBIT_TEST_CONNECTION_STRING = $dsn
    foreach ($suite in @('cluster', 'identity', 'releases', 'services', 'operations', 'quota', 'catalog', 'applications', 'streams', 'connections', 'resolver', 'caching')) {
        Invoke-OrbitSuite $suite
    }
    $verified = $true
} finally {
    foreach ($key in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key])
    }
    $cleanupErrors = [System.Collections.Generic.List[string]]::new()
    if ($databaseCreated) {
        # Windows 刚终止服务进程时，连接可能尚未释放。只重试本次创建的随机数据库。
        Invoke-OrbitCleanupStep 'DROP DATABASE' {
            & $sqlcmd -S $server -E -C -b -l 30 -d master -Q "DROP DATABASE IF EXISTS [$instance]"
        } -Attempts 3
    }
    if ($created) {
        Invoke-OrbitCleanupStep 'LocalDB stop' { & $localdb stop $instance -i }
        Invoke-OrbitCleanupStep 'LocalDB delete' { & $localdb delete $instance }
    }
    if ($cleanupErrors.Count) {
        # 套件失败时保留原始异常及调用栈。若套件通过，清理失败也必须让 CI 报错。
        $message = "LocalDB cleanup failed for $instance. " + ($cleanupErrors -join ', ')
        if ($verified) { throw $message }
        Write-Warning $message -WarningAction Continue
    }
}
