using System.Globalization;
using System.Text;
using DataTrace.Domain.Constants;
using DataTrace.Contracts;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;

namespace DataTrace.Tests;

/// <summary>CSV 导出：转义规则、中文 BOM、数值与文件名约定。</summary>
public class CsvExporterTests
{
    [Fact]
    public void Build_writes_header_then_rows_with_newline_separator()
    {
        var csv = CsvExporter.Build(
            new[] { "托盘码", "结果", "压力" },
            new[]
            {
                new[] { "P0001", "OK", "12.5" },
                new[] { "P0002", "NG", "25" }
            });

        Assert.Equal("托盘码,结果,压力\nP0001,OK,12.5\nP0002,NG,25", csv);
    }

    [Fact]
    public void Build_with_no_rows_emits_only_header()
        => Assert.Equal("a,b", CsvExporter.Build(new[] { "a", "b" }, Array.Empty<string[]>()));

    [Fact]
    public void BuildRow_uses_the_same_csv_escaping_for_streamed_exports()
        => Assert.Equal("\"a,b\",'=1+1,", CsvExporter.BuildRow(new string?[] { "a,b", "=1+1", null }));

    [Theory]
    [InlineData("含,逗号", "\"含,逗号\"")]
    [InlineData("含\"引号", "\"含\"\"引号\"")]
    [InlineData("第一行\n第二行", "\"第一行\n第二行\"")]
    [InlineData("回车\r", "\"回车\r\"")]
    [InlineData("普通文本", "普通文本")]
    public void Build_escapes_special_characters(string value, string expected)
    {
        var csv = CsvExporter.Build(new[] { "h" }, new[] { new[] { value } });
        Assert.Equal("h\n" + expected, csv);
    }

    [Fact]
    public void Build_renders_null_as_empty_cell()
        => Assert.Equal("a,b\n1,", CsvExporter.Build(new[] { "a", "b" }, new[] { new string?[] { "1", null } }));

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("+CMD|'/c calc'!A1", "'+CMD|'/c calc'!A1")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    public void Build_neutralises_cells_that_excel_would_run_as_a_formula(string value, string expected)
    {
        var csv = CsvExporter.Build(new[] { "h" }, new[] { new[] { value } });

        Assert.Equal("h\n" + expected, csv);
    }

    [Fact]
    public void Build_still_quotes_a_neutralised_cell_that_carries_separators()
        => Assert.Equal("h\n\"'=1,2\"", CsvExporter.Build(new[] { "h" }, new[] { new[] { "=1,2" } }));

    [Fact]
    public void Build_leaves_negative_numbers_alone()
    {
        // 负号不加前缀：限值列取负是正常的，"'-2.5" 会让下游把它当文本。
        Assert.Equal("h\n-2.5", CsvExporter.Build(new[] { "h" }, new[] { new[] { "-2.5" } }));
    }

    [Fact]
    public void Number_uses_invariant_culture_and_trims_trailing_zeros()
    {
        Assert.Equal("12.5", CsvExporter.Number(12.5));
        Assert.Equal("12", CsvExporter.Number(12.0));
        Assert.Equal("-0.25", CsvExporter.Number(-0.25));
        Assert.Equal("0.1235", CsvExporter.Number(0.123456));
        Assert.Equal("1000", CsvExporter.Number(1000));
    }

    [Fact]
    public void Number_does_not_leak_current_culture_decimal_separator()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            // 逗号小数点会把 CSV 列切错，这里锁死不变文化输出。
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1234.5", CsvExporter.Number(1234.5));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void ToBase64_prepends_utf8_bom_for_excel()
    {
        var base64 = CsvExporter.ToBase64("托盘码,结果\nP0001,OK");
        var bytes = Convert.FromBase64String(base64);

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
        var text = Encoding.UTF8.GetString(bytes);
        Assert.StartsWith("\uFEFF", text);
        Assert.Contains("P0001,OK", text);
    }

    [Fact]
    public void File_name_carries_prefix_and_timestamp()
    {
        var name = CsvExporter.FileName("采集记录");

        Assert.StartsWith("采集记录_", name);
        Assert.EndsWith(".csv", name);
        Assert.Matches(@"^采集记录_\d{8}_\d{6}\.csv$", name);
    }

    [Fact]
    public void BuildWithMetadata_writes_all_eleven_fields_before_the_table()
    {
        var metadata = new CsvExportMetadata
        {
            QueryRange = "2026-12-19 00:00:00 ~ 2026-12-19 23:59:59",
            TimeZone = "China Standard Time (UTC+08:00)",
            Filters = "工站=全部工站; 判定=全部",
            Sort = "触发时间 降序",
            Recipe = "R1 · 型号一",
            ConfigVersion = "v12",
            ExportedAt = new DateTime(2026, 12, 19, 8, 30, 0),
            MatchedCount = 120,
            ExportedCount = 100,
            Truncated = true,
            SoftwareVersion = "1.1.0+abc1234"
        };

        var csv = CsvExporter.BuildWithMetadata(metadata, ["触发时间", "流水号"], [["2026-12-19 08:00:00", "S1"]]);
        var lines = csv.Split('\n');

        Assert.Equal("元数据项,值", lines[0]);
        Assert.Equal(
            [
                "查询时间范围", "时区", "筛选条件", "排序条件", "配方", "配置版本",
                "导出时间", "命中条数", "导出条数", "是否截断", "软件版本"
            ],
            lines.Skip(1).Take(11).Select(line => line.Split(',')[0]).ToArray());
        Assert.Equal("查询时间范围,2026-12-19 00:00:00 ~ 2026-12-19 23:59:59", lines[1]);
        Assert.Equal("时区,China Standard Time (UTC+08:00)", lines[2]);
        Assert.Equal("筛选条件,工站=全部工站; 判定=全部", lines[3]);
        Assert.Equal("排序条件,触发时间 降序", lines[4]);
        Assert.Equal("配方,R1 · 型号一", lines[5]);
        Assert.Equal("配置版本,v12", lines[6]);
        Assert.Equal("导出时间,2026-12-19 08:30:00", lines[7]);
        Assert.Equal("命中条数,120", lines[8]);
        Assert.Equal("导出条数,100", lines[9]);
        Assert.Equal("是否截断,是", lines[10]);
        Assert.Equal("软件版本,1.1.0+abc1234", lines[11]);
        Assert.Equal("", lines[12]);
        Assert.Equal("触发时间,流水号", lines[13]);
        Assert.Equal("2026-12-19 08:00:00,S1", lines[14]);
    }

    [Fact]
    public void BuildWithMetadata_marks_missing_fields_as_not_applicable()
    {
        var csv = CsvExporter.BuildWithMetadata(new CsvExportMetadata(), ["h"], Array.Empty<string[]>());

        Assert.Contains("查询时间范围,不适用", csv);
        Assert.Contains("时区,不适用", csv);
        Assert.Contains("筛选条件,不适用", csv);
        Assert.Contains("排序条件,不适用", csv);
        Assert.Contains("配方,不适用", csv);
        Assert.Contains("配置版本,不适用", csv);
        Assert.Contains("导出时间,不适用", csv);
        Assert.Contains("命中条数,不适用", csv);
        Assert.Contains("导出条数,不适用", csv);
        Assert.Contains("是否截断,不适用", csv);
        Assert.Contains("软件版本,不适用", csv);
        Assert.EndsWith("\n\nh", csv);
    }
}

/// <summary>SVG 折线图计算：量程、抽稀、坐标映射与刻度。</summary>
/// <summary>折线图数据准备：量程、尖峰保留抽稀与标签格式。</summary>
public class ChartUtilTests
{
    [Fact]
    public void Range_of_empty_values_returns_unit_interval()
        => Assert.Equal((0d, 1d), ChartUtil.Range(new List<float>()));

    [Fact]
    public void Range_of_flat_positive_series_pads_by_percentage()
    {
        var (min, max) = ChartUtil.Range(new List<float> { 5f, 5f, 5f });
        Assert.Equal(4.75, min, precision: 6);
        Assert.Equal(5.25, max, precision: 6);
    }

    [Fact]
    public void Range_of_flat_zero_series_pads_by_one()
    {
        var (min, max) = ChartUtil.Range(new List<float> { 0f, 0f });
        Assert.Equal(-1d, min);
        Assert.Equal(1d, max);
    }

    [Fact]
    public void Range_returns_true_extremes_for_varying_series()
    {
        var (min, max) = ChartUtil.Range(new List<float> { 3f, -2f, 7f });
        Assert.Equal(-2d, min);
        Assert.Equal(7d, max);
    }

    [Fact]
    public void Range_works_for_double_series()
    {
        var (min, max) = ChartUtil.Range(new List<double> { 1.5, 9.5 });
        Assert.Equal(1.5, min);
        Assert.Equal(9.5, max);

        var flat = ChartUtil.Range(new List<double> { 10, 10 });
        Assert.Equal(9.5, flat.Min, precision: 6);
        Assert.Equal(10.5, flat.Max, precision: 6);
    }

    /// <summary>
    /// "X 就是点序号"的调用方（折线图）靠这份下标只给留下的点建 X 列：
    /// 留下的点数必须受上限约束，且末点要在，否则曲线右端会被截短一截。
    /// </summary>
    [Fact]
    public void SampleIndices_stays_within_the_limit_and_keeps_the_last_point()
    {
        var values = Enumerable.Range(0, 5000).Select(i => (float)(i % 13)).ToArray();

        var indices = ChartUtil.SampleIndices(values, 600);

        Assert.True(indices.Length <= 602, $"抽稀没起作用：{indices.Length} 个点");
        Assert.Equal(0, indices[0]);
        Assert.Equal(4999, indices[^1]);
        Assert.Equal(indices.OrderBy(i => i), indices);

        // 短序列原样全留，图上的点数与数据一致。
        Assert.Equal(Enumerable.Range(0, 5), ChartUtil.SampleIndices([3f, 1f, 4f, 1f, 5f], 600));
    }

    [Fact]
    public void SampleEnvelope_keeps_a_spike_that_even_sampling_would_miss()
    {
        // 尖峰放在 517：等间隔取点（maxPoints=20，步长约 52.6）命不中这个下标。
        var values = Enumerable.Repeat(10f, 1000).ToArray();
        values[517] = 999f;
        var xs = Enumerable.Range(0, 1000).Select(i => (float)i).ToArray();

        var (outX, outY, min, max) = ChartUtil.SampleEnvelope(values, xs, 20);

        Assert.Equal(10d, min, precision: 4);
        Assert.Equal(999d, max, precision: 4);
        Assert.Contains(999f, outY);
        Assert.Contains(517f, outX);
    }

    [Fact]
    public void SampleEnvelope_reports_extremes_from_before_the_decimation()
    {
        // 极值必须在抽稀之前算：否则图例上的最小/最大不是真实最值，
        // Y 轴还会按抽稀后的量程画，把尖峰裁到画框外面。
        var values = Enumerable.Repeat(5f, 500).ToArray();
        values[0] = 1f;
        values[499] = 100f;
        var xs = Enumerable.Range(0, 500).Select(i => (float)i).ToArray();

        var (_, _, min, max) = ChartUtil.SampleEnvelope(values, xs, 20);

        Assert.Equal(1d, min, precision: 4);
        Assert.Equal(100d, max, precision: 4);
    }

    [Fact]
    public void SampleEnvelope_keeps_both_ends_of_the_series()
    {
        var values = Enumerable.Range(0, 400).Select(i => (float)(i % 7)).ToArray();
        var xs = Enumerable.Range(0, 400).Select(i => (float)i).ToArray();

        var (outX, _, _, _) = ChartUtil.SampleEnvelope(values, xs, 20);

        Assert.Equal(0f, outX[0]);
        Assert.Equal(399f, outX[^1]);
        Assert.True(outX.Length <= 22, $"抽稀没起作用：{outX.Length} 个点");
    }

    [Fact]
    public void SampleEnvelope_passes_short_series_through_untouched()
    {
        var values = new[] { 3f, 1f, 4f, 1f, 5f };
        var xs = new[] { 0f, 1f, 2f, 3f, 4f };

        var (outX, outY, min, max) = ChartUtil.SampleEnvelope(values, xs, 20);

        Assert.Equal(values, outY);
        Assert.Equal(xs, outX);
        Assert.Equal(1d, min, precision: 4);
        Assert.Equal(5d, max, precision: 4);
    }

    [Fact]
    public void Range_ignores_non_finite_values_and_falls_back_when_all_invalid()
    {
        var (min, max) = ChartUtil.Range(new List<float> { float.NaN, 2f, float.PositiveInfinity, 8f });
        Assert.Equal(2d, min, precision: 4);
        Assert.Equal(8d, max, precision: 4);
        Assert.Equal((0d, 1d), ChartUtil.Range(new List<float> { float.NaN, float.NegativeInfinity }));
        Assert.Equal((0d, 1d), ChartUtil.Range(new List<double> { double.NaN, double.PositiveInfinity }));
        Assert.True(ChartUtil.HasInvalidValues([1f, float.NaN]));
        Assert.False(ChartUtil.HasInvalidValues([1f, 2f]));
    }

    [Fact]
    public void Polyline_emits_space_separated_coordinates()
    {
        var points = ChartUtil.Polyline(new List<float> { 0f, 1f }, new ChartBox(100, 100), 0, 1);
        Assert.Equal("52,74 86,12", points);
    }

    [Fact]
    public void Polyline_of_empty_series_is_empty()
        => Assert.Equal("", ChartUtil.Polyline(new List<float>(), new ChartBox(100, 100), 0, 1));

    [Fact]
    public void Ticks_produce_requested_number_of_even_steps()
    {
        Assert.Equal(new[] { 0d, 2.5, 5d, 7.5, 10d }, ChartUtil.Ticks(0, 10));
        Assert.Equal(new[] { 0d, 5d, 10d }, ChartUtil.Ticks(0, 10, 3));
    }

    [Fact]
    public void Ticks_coerce_invalid_count_to_two()
    {
        Assert.Equal(new[] { -1d, 1d }, ChartUtil.Ticks(-1, 1, 1));
        Assert.Equal(new[] { -1d, 1d }, ChartUtil.Ticks(-1, 1, 0));
    }

    [Theory]
    [InlineData(100000, "1.0E+5")]
    [InlineData(250, "250")]
    [InlineData(12.34, "12.3")]
    [InlineData(0.1234, "0.123")]
    [InlineData(-0.5, "-0.500")]
    public void Label_keeps_axis_caption_short(double value, string expected)
        => Assert.Equal(expected, ChartUtil.Label(value));

    [Fact]
    public void Colors_cycle_through_the_three_series_palette()
    {
        Assert.Equal(ChartColors.Primary, ChartColors.ByIndex(0));
        Assert.Equal(ChartColors.Secondary, ChartColors.ByIndex(1));
        Assert.Equal(ChartColors.Third, ChartColors.ByIndex(2));
        Assert.Equal(ChartColors.Primary, ChartColors.ByIndex(3));
    }

    [Fact]
    public void Judgement_color_switches_to_alert_for_ng()
    {
        Assert.Equal(ChartColors.Alert, ChartColors.ForJudgement(true));
        Assert.Equal(ChartColors.Primary, ChartColors.ForJudgement(false));
    }

    [Fact]
    public void LineSeries_defaults_to_primary_color()
    {
        var series = new LineSeries { Name = "压力", Values = [1f] };
        Assert.Equal(ChartColors.Primary, series.Color);
        Assert.Null(series.XValues);
        Assert.Null(series.Unit);
    }

    [Fact]
    public void LineSeries_can_carry_custom_x_axis_and_unit()
    {
        var series = new LineSeries
        {
            Name = "位移压力",
            Values = [1f, 2f],
            XValues = [0f, 1f],
            Unit = "mm"
        };

        Assert.Equal("位移压力", series.Name);
        Assert.Equal(new[] { 0f, 1f }, series.XValues);
        Assert.Equal("mm", series.Unit);
    }

            [Fact]
            public void ChartBox_computes_plot_area_from_padding()
            {
                var box = new ChartBox(200, 100);
                Assert.Equal(52, box.Left);
                Assert.Equal(14, box.Right);
                Assert.Equal(134, box.PlotWidth);
                Assert.Equal(62, box.PlotHeight);
            }

            [Fact]
            public void ChartBox_guards_against_degenerate_sizes()
            {
                var box = new ChartBox(40, 20);
                Assert.Equal(1, box.PlotWidth);
                Assert.Equal(1, box.PlotHeight);
            }

            [Fact]
            public void ChartBox_maps_first_and_last_index_to_plot_edges()
            {
                var box = new ChartBox(200, 100);
                Assert.Equal(52, box.X(0, 5));
                Assert.Equal(119, box.X(2, 5));
                Assert.Equal(186, box.X(4, 5));
            }

            [Fact]
            public void ChartBox_centers_single_point_series()
                => Assert.Equal(52 + (200 - 52 - 14) / 2.0, new ChartBox(200, 100).X(0, 1));

            [Fact]
            public void ChartBox_maps_y_axis_top_to_max_and_bottom_to_min()
            {
                var box = new ChartBox(200, 100);
                Assert.Equal(74, box.Y(0, 0, 10));
                Assert.Equal(12, box.Y(10, 0, 10));
                Assert.Equal(43, box.Y(5, 0, 10));
            }

            [Fact]
            public void ChartBox_y_axis_tolerates_flat_range()
            {
                var box = new ChartBox(200, 100);
                // 量程为 0 时不能除零，退化为把点画在底部。
                var y = box.Y(5, 5, 5);
                Assert.True(double.IsFinite(y));
            }

    [Theory]
    [InlineData("config/plc", "PLC 连接")]
    [InlineData("config/stations", "工站配置")]
    [InlineData("users", "用户")]
    [InlineData("logs", "审计日志")]
    [InlineData("alarms", "报警")]
    [InlineData("simulate", "PLC 仿真")]
    public void PageTitle_maps_known_routes(string path, string expected)
        => Assert.Equal(expected, DisplayLabels.PageTitle(path));

    [Theory]
    [InlineData("bogus")]
    [InlineData("account/logout")]
    [InlineData(null)]
    public void PageTitle_returns_null_for_unknown_so_callers_can_decide(string? path)
        => Assert.Null(DisplayLabels.PageTitle(path));

    [Fact]
    public void PageTitle_is_case_insensitive()
        => Assert.Equal("用户", DisplayLabels.PageTitle("USERS"));

    [Fact]
    public void LimitRange_names_both_bounds()
        => Assert.Equal("5 ~ 20", DisplayLabels.LimitRange(5, 20));

    [Fact]
    public void LimitRange_says_unconfigured_only_when_both_bounds_are_absent()
        => Assert.Equal("未配置", DisplayLabels.LimitRange(null, null));

    [Fact]
    public void LimitRange_uses_em_dash_for_a_missing_upper_bound()
        => Assert.Equal("5 ~ —", DisplayLabels.LimitRange(5, null));

    [Fact]
    public void LimitRange_uses_em_dash_for_a_missing_lower_bound()
        => Assert.Equal("— ~ 60", DisplayLabels.LimitRange(null, 60));

    [Fact]
    public void LimitRange_formats_invariantly()
        => Assert.Equal("0.5 ~ 1234.568", DisplayLabels.LimitRange(0.5, 1234.5678));

    [Theory]
    [InlineData("Create", true)]
    [InlineData("Save", true)]
    [InlineData("Delete", true)]
    [InlineData("Export", false)]
    [InlineData("Login", false)]
    [InlineData("Logout", false)]
    [InlineData("LoginFailed", false)]
    [InlineData("Unlock", false)]
    [InlineData("Backup", false)]
    [InlineData("DeleteRuntimeMonth", false)]
    [InlineData("ArchiveAndPurge", false)]
    [InlineData("AcknowledgeBatch", false)]
    public void IsChangeAction_separates_edits_from_events(string action, bool expected)
        => Assert.Equal(expected, DisplayLabels.IsChangeAction(action));

    [Theory]
    [InlineData("Update", "修改")]
    [InlineData("LoginFailed", "登录失败")]
    [InlineData("Unlock", "解除锁定")]
    [InlineData("DeleteRuntimeMonth", "清理运行数据")]
    [InlineData("ArchiveAndPurge", "归档并清理审计")]
    [InlineData("AcknowledgeBatch", "批量接手")]
    public void AuditAction_names_the_user_management_actions(string action, string expected)
        => Assert.Equal(expected, DisplayLabels.AuditAction(action));

    [Fact]
    public void KnownAuditActions_covers_every_action_the_user_page_writes()
        => Assert.All(
            new[]
            {
                "Create", "Update", "Delete", "ResetPassword", "Unlock",
                "Export", "Backup", "DeleteRuntimeMonth", "ArchiveAndPurge"
            },
            action => Assert.Contains(action, DisplayLabels.KnownAuditActions));

    [Theory]
    [InlineData(AppRoles.Administrator, "管理员")]
    [InlineData(AppRoles.Engineer, "工程师")]
    [InlineData(AppRoles.Operator, "操作员")]
    [InlineData(AppRoles.Viewer, "访客")]
    public void RoleText_names_each_role(string role, string expected)
        => Assert.Equal(expected, DisplayLabels.RoleText(role));

    [Fact]
    public void RoleText_falls_back_to_the_raw_code_for_unknown_roles()
        => Assert.Equal("Supervisor", DisplayLabels.RoleText("Supervisor"));

    [Theory]
    [InlineData(
        AppRoles.Administrator,
        "可查看全部页面并导出；可接手报警、创建/处置/复核质量异常；可配置并管理用户。")]
    [InlineData(
        AppRoles.Engineer,
        "可查看业务与诊断页面并导出；可接手报警、创建/处置/复核质量异常；可配置，不可管理用户。")]
    [InlineData(
        AppRoles.Operator,
        "可查看看板、报警、查询、报表和质量异常；可接手报警、创建/处置质量异常；不可导出、复核或配置。")]
    [InlineData(
        AppRoles.Viewer,
        "只读查看看板、报警、查询、报表、质量异常和波形；不可导出、接手报警、创建/处置/复核异常或配置。")]
    public void RoleHint_matches_the_existing_permission_matrix(string role, string expected)
        => Assert.Equal(expected, DisplayLabels.RoleHint(role));
}

/// <summary>登录后回跳：目标地址来自查询串/表单，属于用户可控输入，必须挡住站外地址。</summary>
public class ReturnUrlTests
{
    [Theory]
    [InlineData("/query")]
    [InlineData("/query?size=100")]
    [InlineData("/record/123")]
    public void Accepts_root_relative_paths(string url)
        => Assert.True(ReturnUrl.IsLocal(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("query")]
    [InlineData("//evil.example/x")]
    [InlineData(@"/\evil.example/x")]
    [InlineData("http://evil.example/x")]
    [InlineData("https://evil.example")]
    [InlineData("javascript:alert(1)")]
    public void Rejects_anything_that_is_not_a_same_site_path(string? url)
        => Assert.False(ReturnUrl.IsLocal(url));

    [Fact]
    public void Successful_sign_in_goes_to_the_target_or_the_dashboard()
    {
        Assert.Equal("/query?size=100", ReturnUrl.AfterSignIn("/query?size=100"));
        Assert.Equal("/", ReturnUrl.AfterSignIn(null));
        Assert.Equal("/", ReturnUrl.AfterSignIn("//evil.example"));
    }

    [Fact]
    public void Failed_sign_in_re_carries_the_target_so_the_retry_does_not_lose_it()
    {
        // 目标里的 ? 与 & 必须转义，否则第二次提交时 ReturnUrl 会在第一个 & 处被截断。
        Assert.Equal("/login?error=1&ReturnUrl=%2Fquery%3Fsize%3D100",
            ReturnUrl.AfterSignInFailed("/query?size=100"));
        Assert.Equal("/login?error=1", ReturnUrl.AfterSignInFailed(null));
        Assert.Equal("/login?error=1", ReturnUrl.AfterSignInFailed("//evil.example"));
    }

    [Fact]
    public void Round_trips_a_target_that_itself_carries_a_query()
    {
        var failed = ReturnUrl.AfterSignInFailed("/query?size=100");
        var value = failed.Split("ReturnUrl=")[1];
        Assert.Equal("/query?size=100", Uri.UnescapeDataString(value));
    }

    [Fact]
    public void Remember_me_survives_the_failed_round_trip_so_the_tick_does_not_reset()
    {
        // 重输一次就得重新勾选的话，用户多半不会再勾——下一次开浏览器被登出时还以为自己勾过。
        Assert.Equal("/login?error=1&remember=1",
            ReturnUrl.AfterSignInFailed(null, ReturnUrl.BadCredentialsError, rememberMe: true));

        // 带深链接时也要一起带上，否则从 MES 拷进来的那条记录地址上重输一次就白勾了。
        Assert.Equal("/login?error=locked&ReturnUrl=%2Fusers&remember=1",
            ReturnUrl.AfterSignInFailed("/users", ReturnUrl.LockedError, rememberMe: true));
    }

    [Fact]
    public void Failure_reason_travels_with_the_target_so_the_login_page_can_explain_itself()
    {
        Assert.Equal("/login?error=locked&ReturnUrl=%2Fquery",
            ReturnUrl.AfterSignInFailed("/query", ReturnUrl.LockedError));
        Assert.Equal("/login?error=crosssite", ReturnUrl.AfterSignInFailed(null, ReturnUrl.CrossSiteError));
        Assert.Equal("/login?error=crosssite&ReturnUrl=%2Fusers",
            ReturnUrl.AfterSignInFailed("/users", ReturnUrl.CrossSiteError));
    }

    [Fact]
    public void Default_error_code_stays_1_so_old_bookmarks_and_assertions_keep_working()
        => Assert.Equal("/login?error=1", ReturnUrl.AfterSignInFailed(null));
}

/// <summary>登录/登出的跨站来源判定：请求不带凭据时，这是唯一一道防线。</summary>
public class CrossSiteRequestGuardTests
{
    [Fact]
    public void Same_origin_header_passes()
        => Assert.True(CrossSiteRequestGuard.IsSameSite("http://machine:5080", null, "machine", 5080));

    [Fact]
    public void Host_case_does_not_matter()
        => Assert.True(CrossSiteRequestGuard.IsSameSite("http://MACHINE:5080", null, "machine", 5080));

    [Fact]
    public void Default_port_is_normalised_away()
        => Assert.True(CrossSiteRequestGuard.IsSameSite("http://machine", null, "machine", 80));

    [Fact]
    public void Foreign_origin_is_rejected()
        => Assert.False(CrossSiteRequestGuard.IsSameSite("http://evil.example", null, "machine", 5080));

    [Fact]
    public void Same_host_on_another_port_is_rejected()
        => Assert.False(CrossSiteRequestGuard.IsSameSite("http://machine:9999", null, "machine", 5080));

    [Fact]
    public void Scheme_downgrade_is_rejected_because_the_authority_differs()
        => Assert.False(CrossSiteRequestGuard.IsSameSite("https://machine", null, "machine", 80));

    [Fact]
    public void Opaque_origin_is_rejected()
        => Assert.False(CrossSiteRequestGuard.IsSameSite("null", null, "machine", 5080));

    [Fact]
    public void Referer_carries_the_decision_when_origin_is_missing()
    {
        Assert.True(CrossSiteRequestGuard.IsSameSite(null, "http://machine:5080/query?size=100", "machine", 5080));
        Assert.False(CrossSiteRequestGuard.IsSameSite(null, "http://evil.example/attack", "machine", 5080));
    }

    [Fact]
    public void Both_headers_missing_is_allowed_so_non_browser_clients_are_not_broken()
    {
        // 浏览器发起的跨站表单必然带 Origin；两个都没有说明不是浏览器表单。
        Assert.True(CrossSiteRequestGuard.IsSameSite(null, null, "machine", 5080));
        Assert.True(CrossSiteRequestGuard.IsSameSite("", "  ", "machine", 5080));
    }

    [Fact]
    public void Malformed_origin_is_treated_as_foreign()
        => Assert.False(CrossSiteRequestGuard.IsSameSite("not-a-url", null, "machine", 5080));
}
