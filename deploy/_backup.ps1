$script:FullBackupRoots = @('config.db', 'runtime', 'curves', 'archive', 'audit-archive', 'spool')

function Get-FullBackupManifest([string]$BackupSet) {
    $manifestPath = Join-Path $BackupSet 'manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "manifest.json missing: $BackupSet"
    }

    try {
        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-DtJson
    } catch {
        throw "manifest.json is invalid: $($_.Exception.Message)"
    }

    if ([int]$manifest.formatVersion -ne 2 -or [string]$manifest.backupType -ne 'full-data' -or $manifest.complete -ne $true) {
        throw "Unsupported or incomplete backup set; expected formatVersion=2, backupType=full-data, complete=true"
    }

    $roots = @($manifest.roots | ForEach-Object { [string]$_ } | Sort-Object)
    $expectedRoots = @($script:FullBackupRoots | Sort-Object)
    if (($roots -join '|') -cne ($expectedRoots -join '|')) {
        throw "Backup manifest does not cover the required DataRoot roots"
    }

    return $manifest
}

function Initialize-SqliteNative([string]$InstallDir) {
    if (-not ('DataTraceNativeSqlite' -as [type])) {
        $source = @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class DataTraceNativeSqlite
{
    private const int SqliteOk = 0;
    private const int SqliteRow = 100;
    private const int SqliteDone = 101;
    private const int OpenReadOnly = 1;
    private const int OpenReadWrite = 2;
    private const int OpenCreate = 4;
    private const int OpenUri = 64;
    private static IntPtr module;
    private static readonly byte[] MainDatabase = Encoding.UTF8.GetBytes("main\0");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_open_v2")]
    private static extern int OpenV2(IntPtr filename, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_close_v2")]
    private static extern int CloseV2(IntPtr database);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_errmsg")]
    private static extern IntPtr ErrorMessage(IntPtr database);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_busy_timeout")]
    private static extern int BusyTimeout(IntPtr database, int milliseconds);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_prepare_v2")]
    private static extern int PrepareV2(IntPtr database, byte[] sql, int length, out IntPtr statement, IntPtr tail);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_step")]
    private static extern int Step(IntPtr statement);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_text")]
    private static extern IntPtr ColumnText(IntPtr statement, int column);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_finalize")]
    private static extern int Finalize(IntPtr statement);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_init")]
    private static extern IntPtr BackupInit(IntPtr destination, byte[] destinationName, IntPtr source, byte[] sourceName);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_step")]
    private static extern int BackupStep(IntPtr backup, int pages);
    [DllImport("e_sqlite3.dll", CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_backup_finish")]
    private static extern int BackupFinish(IntPtr backup);

    public static void LoadNativeLibrary(string path)
    {
        if (module == IntPtr.Zero)
        {
            module = LoadLibrary(path);
            if (module == IntPtr.Zero)
                throw new InvalidOperationException("Could not load SQLite native library: " + path);
        }
    }

    public static void QuickCheck(string path)
    {
        // immutable=1 ensures this read-only verification does not create
        // transient WAL/SHM files beside a backup payload.
        string immutableUri = new Uri(System.IO.Path.GetFullPath(path)).AbsoluteUri + "?immutable=1";
        IntPtr database = Open(immutableUri, OpenReadOnly | OpenUri);
        IntPtr statement = IntPtr.Zero;
        try
        {
            byte[] sql = Encoding.UTF8.GetBytes("PRAGMA quick_check;\0");
            int result = PrepareV2(database, sql, -1, out statement, IntPtr.Zero);
            if (result != SqliteOk) throw Error(database, "Could not prepare quick_check");
            bool sawRow = false;
            while ((result = Step(statement)) == SqliteRow)
            {
                sawRow = true;
                string row = ReadUtf8(ColumnText(statement, 0));
                if (!String.Equals(row, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SQLite quick_check failed for " + path + ": " + row);
            }
            if (result != SqliteDone || !sawRow)
                throw Error(database, "SQLite quick_check did not complete");
        }
        finally
        {
            if (statement != IntPtr.Zero) Finalize(statement);
            CloseV2(database);
        }
    }

    public static void BackupDatabase(string sourcePath, string destinationPath)
    {
        IntPtr source = Open(sourcePath, OpenReadOnly);
        IntPtr destination = IntPtr.Zero;
        IntPtr backup = IntPtr.Zero;
        try
        {
            destination = Open(destinationPath, OpenReadWrite | OpenCreate);
            BusyTimeout(source, 30000);
            BusyTimeout(destination, 30000);
            backup = BackupInit(destination, MainDatabase, source, MainDatabase);
            if (backup == IntPtr.Zero) throw Error(destination, "Could not initialize SQLite backup");

            int result;
            DateTime busyDeadline = DateTime.UtcNow.AddMinutes(1);
            do
            {
                result = BackupStep(backup, 256);
                if (result == 5 || result == 6)
                {
                    if (DateTime.UtcNow >= busyDeadline)
                        throw Error(destination, "SQLite backup remained busy for over one minute");
                    System.Threading.Thread.Sleep(50);
                }
                else if (result != SqliteOk && result != SqliteDone)
                    throw Error(destination, "SQLite backup failed");
            } while (result != SqliteDone);

            result = BackupFinish(backup);
            backup = IntPtr.Zero;
            if (result != SqliteOk) throw Error(destination, "Could not finish SQLite backup");
        }
        finally
        {
            if (backup != IntPtr.Zero) BackupFinish(backup);
            if (destination != IntPtr.Zero) CloseV2(destination);
            CloseV2(source);
        }
    }

    private static IntPtr Open(string path, int flags)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
        IntPtr filename = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, filename, bytes.Length);
            IntPtr database;
            int result = OpenV2(filename, out database, flags, IntPtr.Zero);
            if (result != SqliteOk)
            {
                string message = database == IntPtr.Zero ? "SQLite open failed" : ReadUtf8(ErrorMessage(database));
                if (database != IntPtr.Zero) CloseV2(database);
                throw new InvalidOperationException("SQLite open failed for " + path + ": " + message);
            }
            return database;
        }
        finally
        {
            Marshal.FreeHGlobal(filename);
        }
    }

    private static string ReadUtf8(IntPtr value)
    {
        if (value == IntPtr.Zero) return String.Empty;
        int length = 0;
        while (Marshal.ReadByte(value, length) != 0) length++;
        byte[] bytes = new byte[length];
        Marshal.Copy(value, bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static Exception Error(IntPtr database, string operation)
    {
        return new InvalidOperationException(operation + ": " + ReadUtf8(ErrorMessage(database)));
    }
}
'@
        Add-Type -TypeDefinition $source -Language CSharp
    }

    $architecture = if ([IntPtr]::Size -eq 8) { 'win-x64' } else { 'win-x86' }
    $nativeDll = Join-Path $InstallDir "runtimes\$architecture\native\e_sqlite3.dll"
    if (-not (Test-Path -LiteralPath $nativeDll -PathType Leaf)) {
        throw "SQLite native library not found: $nativeDll (use the matching 64-bit or 32-bit PowerShell)"
    }
    [DataTraceNativeSqlite]::LoadNativeLibrary($nativeDll)
}

function Get-SqliteQuickCheck([string]$DatabasePath, [string]$InstallDir) {
    Initialize-SqliteNative -InstallDir $InstallDir
    [DataTraceNativeSqlite]::QuickCheck($DatabasePath)
}

function Test-FullBackupPayload([string]$PayloadRoot, $Manifest, [string]$InstallDir) {
    $payloadRoot = (Resolve-Path -LiteralPath $PayloadRoot).Path
    $listed = @{}
    $fileEntries = @($Manifest.files)
    if ($fileEntries.Count -eq 0) {
        throw "Backup manifest has no files"
    }

    $configFound = $false
    foreach ($entry in $fileEntries) {
        $relative = ([string]$entry.file).Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($relative) -or $relative.StartsWith('/') -or $relative -match '^[A-Za-z]:' -or $relative -match '(^|/)\.\.?(/|$)') {
            throw "Unsafe path in backup manifest: $relative"
        }

        $root = ($relative -split '/', 2)[0]
        if ($root -notin $script:FullBackupRoots -or ($root -eq 'config.db' -and $relative -ne 'config.db')) {
            throw "Path is outside the supported full backup roots: $relative"
        }

        $key = $relative.ToLowerInvariant()
        if ($listed.ContainsKey($key)) {
            throw "Duplicate path in backup manifest: $relative"
        }
        $listed[$key] = $true

        $fullPath = [IO.Path]::GetFullPath((Join-Path $payloadRoot ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))))
        $prefix = $payloadRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        if (-not $fullPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Manifest path escapes backup set: $relative"
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            throw "Backup file missing: $relative"
        }

        $item = Get-Item -LiteralPath $fullPath
        if ([long]$entry.sizeBytes -ne $item.Length) {
            throw "Size mismatch for $relative (manifest=$($entry.sizeBytes), actual=$($item.Length))"
        }
        $actualHash = (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -cne ([string]$entry.sha256).ToLowerInvariant()) {
            throw "SHA-256 mismatch for $relative"
        }
        if ([string]$entry.integrity -cne 'ok') {
            throw "Backup entry is marked invalid: $relative ($($entry.integrity))"
        }

        if ($relative -ceq 'config.db') {
            $configFound = $true
            if ([string]$entry.kind -cne 'sqlite') {
                throw "config.db must be marked as a SQLite database"
            }
        }
        if ([string]$entry.kind -ceq 'sqlite') {
            if ($relative -ne 'config.db' -and $relative -notmatch '^runtime/data_.+\.db$') {
                throw "Unexpected SQLite database path: $relative"
            }
            Get-SqliteQuickCheck -DatabasePath $fullPath -InstallDir $InstallDir
        } elseif ([string]$entry.kind -cne 'file') {
            throw "Unknown backup file kind for $relative"
        }
    }

    if (-not $configFound) {
        throw "Backup manifest does not contain required config.db"
    }

    $actualFiles = Get-ChildItem -LiteralPath $payloadRoot -File -Recurse |
        Where-Object { $_.FullName -ine (Join-Path $payloadRoot 'manifest.json') }
    if ($actualFiles.Count -ne $listed.Count) {
        throw "Backup payload has unlisted or missing files (manifest=$($listed.Count), actual=$($actualFiles.Count))"
    }
    foreach ($actual in $actualFiles) {
        $relative = (Get-PathRelativeToRoot -Root $payloadRoot -Path $actual.FullName).Replace('\', '/').ToLowerInvariant()
        if (-not $listed.ContainsKey($relative)) {
            throw "Unlisted file in backup payload: $relative"
        }
    }

    return [pscustomobject]@{
        FileCount = $fileEntries.Count
        DatabaseCount = @($fileEntries | Where-Object { [string]$_.kind -ceq 'sqlite' }).Count
        TotalBytes = [long](($fileEntries | Measure-Object -Property sizeBytes -Sum).Sum)
    }
}

function Test-LiveDataAgainstManifest([string]$DataRoot, $Manifest, [string]$InstallDir) {
    $dataRoot = (Resolve-Path -LiteralPath $DataRoot).Path
    $listed = @{}
    foreach ($entry in @($Manifest.files)) {
        $relative = ([string]$entry.file).Replace('\', '/')
        $fullPath = [IO.Path]::GetFullPath((Join-Path $dataRoot ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))))
        $prefix = $dataRoot.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
        if (-not $fullPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Manifest path escapes live DataRoot: $relative"
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            throw "Restored file missing from DataRoot: $relative"
        }

        $item = Get-Item -LiteralPath $fullPath
        if ([long]$entry.sizeBytes -ne $item.Length) {
            throw "Restored file size mismatch for $relative"
        }
        $actualHash = (Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -cne ([string]$entry.sha256).ToLowerInvariant()) {
            throw "Restored file SHA-256 mismatch for $relative"
        }
        if ([string]$entry.integrity -cne 'ok') {
            throw "Restored manifest entry is marked invalid: $relative"
        }
        if ([string]$entry.kind -ceq 'sqlite') {
            Get-SqliteQuickCheck -DatabasePath $fullPath -InstallDir $InstallDir
        }
        $listed[$relative.ToLowerInvariant()] = $true
    }

    $actual = @{}
    $configPath = Join-Path $dataRoot 'config.db'
    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $actual['config.db'] = $true
    }
    foreach ($root in @('runtime', 'curves', 'archive', 'audit-archive', 'spool')) {
        $rootPath = Join-Path $dataRoot $root
        if (-not (Test-Path -LiteralPath $rootPath -PathType Container)) { continue }
        foreach ($file in (Get-ChildItem -LiteralPath $rootPath -File -Force -Recurse)) {
            $relative = (Get-PathRelativeToRoot -Root $dataRoot -Path $file.FullName).Replace('\', '/')
            if ($root -eq 'runtime' -and $relative -match '^runtime/data_.+\.db-(wal|shm)$') { continue }
            $actual[$relative.ToLowerInvariant()] = $true
        }
    }

    if ($actual.Count -ne $listed.Count) {
        throw "Restored DataRoot has an unexpected file count (manifest=$($listed.Count), actual=$($actual.Count))"
    }
    foreach ($relative in $actual.Keys) {
        if (-not $listed.ContainsKey($relative)) {
            throw "Unexpected file appeared in restored DataRoot: $relative"
        }
    }

    return [pscustomobject]@{
        FileCount = $listed.Count
        DatabaseCount = @($Manifest.files | Where-Object { [string]$_.kind -ceq 'sqlite' }).Count
    }
}

function Get-PathRelativeToRoot([string]$Root, [string]$Path) {
    $fullRoot = [IO.Path]::GetFullPath($Root).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $fullPath = [IO.Path]::GetFullPath($Path)
    $prefix = $fullRoot + [IO.Path]::DirectorySeparatorChar
    if (-not $fullPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path is outside the backup root: $Path"
    }
    return $fullPath.Substring($prefix.Length)
}

function Get-ManifestPropValue($Obj, [string]$Name) {
    # backup-now.ps1 签名时 files 条目是 OrderedDictionary；PSObject.Properties 读不到键，
    # 摘要会把文件行写成空字段。校验时 ConvertFrom-Json 得到 PSCustomObject，两边必须读到同一套值。
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [System.Collections.IDictionary]) {
        if ($Obj.Contains($Name)) { return $Obj[$Name] }
        return $null
    }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return $prop.Value
}

function Get-ManifestPropString($Obj, [string]$Name, [string]$Default = '') {
    $value = Get-ManifestPropValue $Obj $Name
    if ($null -eq $value) { return $Default }
    return [string]$value
}

function Get-ManifestPropBool($Obj, [string]$Name, [bool]$Default = $false) {
    $value = Get-ManifestPropValue $Obj $Name
    if ($null -eq $value) { return $Default }
    return [bool]$value
}

function Get-ManifestPropLong($Obj, [string]$Name, [long]$Default = 0) {
    $value = Get-ManifestPropValue $Obj $Name
    if ($null -eq $value) { return $Default }
    return [long]$value
}

function Get-BackupManifestCanonicalString($Manifest) {
    $sb = New-Object System.Text.StringBuilder
    $roots = @()
    if ($Manifest.PSObject.Properties['roots'] -and $null -ne $Manifest.roots) {
        $roots = @($Manifest.roots | ForEach-Object { [string]$_ } | Sort-Object { $_ } -CaseSensitive)
    }
    $months = @()
    if ($Manifest.PSObject.Properties['databaseMonths'] -and $null -ne $Manifest.databaseMonths) {
        $months = @($Manifest.databaseMonths | ForEach-Object { [string]$_ } | Sort-Object { $_ } -CaseSensitive)
    }

    $lines = @(
        "formatVersion=$(Get-ManifestPropLong $Manifest 'formatVersion' 0)"
        "backupType=$(Get-ManifestPropString $Manifest 'backupType')"
        "complete=$(if (Get-ManifestPropBool $Manifest 'complete' $false) { 'true' } else { 'false' })"
        "appVersion=$(Get-ManifestPropString $Manifest 'appVersion')"
        "softwareVersion=$(Get-ManifestPropString $Manifest 'softwareVersion')"
        "buildCommit=$(Get-ManifestPropString $Manifest 'buildCommit')"
        "configVersion=$(Get-ManifestPropLong $Manifest 'configVersion' 0)"
        "configSchemaVersion=$(Get-ManifestPropString $Manifest 'configSchemaVersion')"
        "backupTaskId=$(Get-ManifestPropString $Manifest 'backupTaskId')"
        "generatedAt=$(Get-ManifestPropString $Manifest 'generatedAt')"
        "createdAt=$(Get-ManifestPropString $Manifest 'createdAt')"
        "finishedAt=$(Get-ManifestPropString $Manifest 'finishedAt')"
        "dataRoot=$(Get-ManifestPropString $Manifest 'dataRoot')"
        "roots=$($roots -join ',')"
        "databaseMonths=$($months -join ',')"
        "spoolIncluded=$(if (Get-ManifestPropBool $Manifest 'spoolIncluded' $false) { 'true' } else { 'false' })"
        "spoolFileCount=$(Get-ManifestPropLong $Manifest 'spoolFileCount' 0)"
        "spoolBytes=$(Get-ManifestPropLong $Manifest 'spoolBytes' 0)"
        "mesOutboxIncluded=$(if (Get-ManifestPropBool $Manifest 'mesOutboxIncluded' $false) { 'true' } else { 'false' })"
        "mesOutboxTotalCount=$(Get-ManifestPropLong $Manifest 'mesOutboxTotalCount' 0)"
        "curveReferenceCount=$(Get-ManifestPropLong $Manifest 'curveReferenceCount' 0)"
        "archiveReferenceCount=$(Get-ManifestPropLong $Manifest 'archiveReferenceCount' 0)"
        "referenceIntegrityOk=$(if (Get-ManifestPropBool $Manifest 'referenceIntegrityOk' $false) { 'true' } else { 'false' })"
    )
    foreach ($line in $lines) {
        [void]$sb.Append($line).Append("`n")
    }

    $sortedFiles = @()
    if ($Manifest.PSObject.Properties['files'] -and $null -ne $Manifest.files) {
        $sortedFiles = @($Manifest.files | Sort-Object { Get-ManifestPropString $_ 'file' } -CaseSensitive)
    }
    foreach ($f in $sortedFiles) {
        $fileName = Get-ManifestPropString $f 'file'
        $kind = Get-ManifestPropString $f 'kind'
        $size = Get-ManifestPropLong $f 'sizeBytes' 0
        $sha = (Get-ManifestPropString $f 'sha256').ToLowerInvariant()
        $integrity = Get-ManifestPropString $f 'integrity'
        $dbMonth = Get-ManifestPropString $f 'databaseMonth'
        [void]$sb.Append("file:$fileName|$kind|$size|$sha|$integrity|$dbMonth").Append("`n")
    }
    return $sb.ToString()
}

function ConvertTo-SigningKeyBytes([string]$Raw) {
    $trimmed = $Raw.Trim()
    if ($trimmed.Length -eq 64 -and $trimmed -match '^[0-9A-Fa-f]{64}$') {
        $bytes = New-Object byte[] 32
        for ($i = 0; $i -lt 32; $i++) {
            $bytes[$i] = [Convert]::ToByte($trimmed.Substring($i * 2, 2), 16)
        }
        return $bytes
    }
    try {
        $decoded = [Convert]::FromBase64String($trimmed)
        if ($decoded.Length -ge 16) { return $decoded }
    } catch {}
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($trimmed)) } finally { $sha.Dispose() }
}

function Resolve-BackupSigningKey([string]$InstallDir, [int]$RequestedVersion = 0) {
    $keyPath = ''
    $envName = 'DATATRACE_BACKUP_SIGNING_KEY'
    foreach ($cfgName in @('appsettings.Production.json', 'customer.json')) {
        $cfgPath = Join-Path $InstallDir $cfgName
        if (-not (Test-Path -LiteralPath $cfgPath -PathType Leaf)) { continue }
        try {
            $cfg = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($cfg.PSObject.Properties['Backup'] -and $cfg.Backup) {
                if ($cfg.Backup.PSObject.Properties['SigningKeyPath'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.Backup.SigningKeyPath)) {
                    $keyPath = [string]$cfg.Backup.SigningKeyPath
                } elseif (-not $keyPath -and $cfg.Backup.PSObject.Properties['EncryptionKeyRingPath'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.Backup.EncryptionKeyRingPath)) {
                    $keyPath = [string]$cfg.Backup.EncryptionKeyRingPath
                }
                if ($cfg.Backup.PSObject.Properties['SigningKeyEnvVar'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.Backup.SigningKeyEnvVar)) {
                    $envName = [string]$cfg.Backup.SigningKeyEnvVar
                }
            }
        } catch {}
    }

    $rawContent = $null
    $sourceLabel = ''
    if (-not [string]::IsNullOrWhiteSpace($keyPath) -and (Test-Path -LiteralPath $keyPath -PathType Leaf)) {
        $rawContent = Get-Content -LiteralPath $keyPath -Raw -Encoding UTF8
        $sourceLabel = 'key-ring'
    } else {
        $envVal = [Environment]::GetEnvironmentVariable($envName)
        if (-not [string]::IsNullOrWhiteSpace($envVal)) {
            $rawContent = $envVal
            $sourceLabel = 'environment'
        }
    }

    if ([string]::IsNullOrWhiteSpace($rawContent)) { return $null }
    $trimmed = $rawContent.Trim()
    if ($trimmed.StartsWith('{')) {
        try {
            $ring = $trimmed | ConvertFrom-Json
            $targetVer = if ($RequestedVersion -gt 0) { $RequestedVersion } else { [int]$ring.currentVersion }
            $match = @($ring.keys | Where-Object { [int]$_.version -eq $targetVer }) | Select-Object -First 1
            if ($match) {
                return [pscustomobject]@{
                    Key = [Convert]::FromBase64String([string]$match.key)
                    Version = [int]$match.version
                    Source = $sourceLabel
                }
            }
        } catch {}
    }

    if ($RequestedVersion -le 1) {
        return [pscustomobject]@{
            Key = ConvertTo-SigningKeyBytes $trimmed
            Version = 1
            Source = if ($sourceLabel -eq 'key-ring') { 'key-file' } else { $sourceLabel }
        }
    }
    return $null
}

function New-BackupManifestSignature($Manifest, [string]$InstallDir) {
    $canonical = [System.Text.Encoding]::UTF8.GetBytes((Get-BackupManifestCanonicalString $Manifest))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $canonicalSha = ([BitConverter]::ToString($sha.ComputeHash($canonical))).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }

    $keyInfo = Resolve-BackupSigningKey -InstallDir $InstallDir
    $signedAt = (Get-Date).ToString('o')
    if ($null -ne $keyInfo) {
        $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,$keyInfo.Key)
        try {
            $sigHex = ([BitConverter]::ToString($hmac.ComputeHash($canonical))).Replace('-', '').ToLowerInvariant()
        } finally { $hmac.Dispose() }
        return [ordered]@{
            algorithm = 'hmac-sha256'
            keyVersion = [int]$keyInfo.Version
            keySource = [string]$keyInfo.Source
            canonicalSha256 = $canonicalSha
            signature = $sigHex
            signedAt = $signedAt
        }
    }

    return [ordered]@{
        algorithm = 'sha256-digest'
        keyVersion = 0
        keySource = 'none'
        canonicalSha256 = $canonicalSha
        signature = $canonicalSha
        signedAt = $signedAt
    }
}

function Test-BackupManifestSignature($Manifest, [string]$InstallDir) {
    if (-not $Manifest.PSObject.Properties['signature'] -or $null -eq $Manifest.signature) {
        throw "Backup manifest signature is missing (manifest may be tampered or legacy)"
    }
    $sig = $Manifest.signature
    $alg = Get-ManifestPropString $sig 'algorithm'
    $claimedSha = (Get-ManifestPropString $sig 'canonicalSha256').ToLowerInvariant()
    $claimedSig = (Get-ManifestPropString $sig 'signature').ToLowerInvariant()
    if ([string]::IsNullOrWhiteSpace($claimedSha) -or [string]::IsNullOrWhiteSpace($claimedSig)) {
        throw "Backup manifest signature fields are incomplete"
    }

    $canonical = [System.Text.Encoding]::UTF8.GetBytes((Get-BackupManifestCanonicalString $Manifest))
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $actualSha = ([BitConverter]::ToString($sha.ComputeHash($canonical))).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }

    if ($actualSha -cne $claimedSha) {
        throw "Backup manifest canonical digest mismatch (manifest.json may have been tampered with); claimed=$claimedSha actual=$actualSha"
    }

    if ($alg -eq 'hmac-sha256') {
        $keyVer = [int](Get-ManifestPropLong $sig 'keyVersion' 1)
        $keyInfo = Resolve-BackupSigningKey -InstallDir $InstallDir -RequestedVersion $keyVer
        if ($null -eq $keyInfo) {
            throw "Backup manifest requires HMAC-SHA256 signing key (keyVersion=$keyVer) which is not configured"
        }
        $hmac = New-Object System.Security.Cryptography.HMACSHA256 (,$keyInfo.Key)
        try {
            $expectedHmac = ([BitConverter]::ToString($hmac.ComputeHash($canonical))).Replace('-', '').ToLowerInvariant()
        } finally { $hmac.Dispose() }
        if ($expectedHmac -cne $claimedSig) {
            throw "Backup manifest HMAC-SHA256 signature verification failed (tampered)"
        }
    } elseif ($alg -eq 'sha256-digest') {
        if ($actualSha -cne $claimedSig) {
            throw "Backup manifest sha256-digest signature mismatch"
        }
    } else {
        throw "Unsupported backup manifest signature algorithm: $alg"
    }
}

function Assert-FullBackupSet([string]$BackupSet, [string]$InstallDir) {
    $BackupSet = (Resolve-Path -LiteralPath $BackupSet).Path
    $manifest = Get-FullBackupManifest -BackupSet $BackupSet
    Test-BackupManifestSignature -Manifest $manifest -InstallDir $InstallDir
    $summary = Test-FullBackupPayload -PayloadRoot $BackupSet -Manifest $manifest -InstallDir $InstallDir
    return [pscustomobject]@{
        Path = $BackupSet
        Manifest = $manifest
        Summary = $summary
    }
}

function Get-LatestFullBackupSet([string]$BackupRoot) {
    if (-not (Test-Path -LiteralPath $BackupRoot -PathType Container)) {
        throw "No backups folder: $BackupRoot"
    }

    foreach ($directory in (Get-ChildItem -LiteralPath $BackupRoot -Directory | Sort-Object Name -Descending)) {
        if ($directory.Name -like 'pre-restore-*' -or $directory.Name -like 'upgrade-*' -or $directory.Name -like '.incomplete-*') {
            continue
        }
        try {
            $null = Get-FullBackupManifest -BackupSet $directory.FullName
            return $directory.FullName
        } catch {
            continue
        }
    }

    throw "No complete full-data backup sets under $BackupRoot"
}
