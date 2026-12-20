namespace DataTrace.Hosting.Linux;

/// <summary>Linux systemd 发布模板生成器：unit、journald、tmpfiles 与权限约定集中定义，便于测试与安装脚本复用。</summary>
public static class LinuxSystemdTemplates
{
    public const string DefaultUser = "datatrace";
    public const string DefaultGroup = "datatrace";
    public const string DefaultInstallDir = "/opt/datatrace";
    public const string DefaultDataRoot = "/var/lib/datatrace";
    public const string DefaultLogDir = "/var/log/datatrace";
    public const string DefaultCertDir = "/etc/datatrace/certs";

    public static string RenderUnit(
        string installDir = DefaultInstallDir,
        string user = DefaultUser,
        string group = DefaultGroup,
        string dataRoot = DefaultDataRoot,
        int port = 5080,
        int restartDelaySeconds = 5,
        int startLimitBurst = 5,
        int stopTimeoutSeconds = 60)
    {
        return $"""
            [Unit]
            Description=DataTrace Industrial Data Collection Service
            After=network-online.target local-fs.target
            Wants=network-online.target

            [Service]
            Type=notify
            User={user}
            Group={group}
            WorkingDirectory={installDir}
            EnvironmentFile=/etc/datatrace/datatrace.env
            Environment=ASPNETCORE_ENVIRONMENT=Production
            Environment=ASPNETCORE_URLS=http://0.0.0.0:{port}
            Environment=DataRoot={dataRoot}
            ExecStart={installDir}/DataTrace.Web
            Restart=on-failure
            RestartSec={restartDelaySeconds}
            StartLimitIntervalSec=300
            StartLimitBurst={startLimitBurst}
            KillSignal=SIGTERM
            TimeoutStopSec={stopTimeoutSeconds}
            SyslogIdentifier=datatrace
            StandardOutput=journal
            StandardError=journal
            NoNewPrivileges=true
            PrivateTmp=true
            ProtectSystem=full
            ProtectHome=true
            ReadWritePaths={dataRoot} {DefaultLogDir}
            ReadOnlyPaths=/etc/datatrace {DefaultCertDir}
            UMask=0027

            [Install]
            WantedBy=multi-user.target
            """;
    }

    public static string RenderJournaldDropIn(string maxUse = "1G", int maxRetentionDays = 30)
        => $"""
            [Journal]
            Storage=persistent
            SystemMaxUse={maxUse}
            MaxRetentionSec={maxRetentionDays}d
            RateLimitIntervalSec=30s
            RateLimitBurst=5000
            """;

    public static string RenderTmpfiles(string dataRoot = DefaultDataRoot, string logDir = DefaultLogDir, string certDir = DefaultCertDir)
        => $"""
            d {dataRoot} 0750 {DefaultUser} {DefaultGroup} -
            d {logDir} 0750 {DefaultUser} {DefaultGroup} -
            d /etc/datatrace 0750 root {DefaultGroup} -
            d {certDir} 0750 root {DefaultGroup} -
            d {dataRoot}/backups 0750 {DefaultUser} {DefaultGroup} -
            """;
}
