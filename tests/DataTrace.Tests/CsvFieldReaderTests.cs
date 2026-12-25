using DataTrace.Collector;

namespace DataTrace.Tests;

public class CsvFieldReaderTests
{
    [Fact]
    public void Quoted_comma_and_escaped_quote_stay_in_the_cell()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("name,force\n\"A,B \"\"x\"\"\",12.5\n");
        Assert.True(CsvFieldReader.TryParse(bytes, out var row, out var error), error);
        Assert.Equal("A,B \"x\"", row["name"]);
        Assert.True(CsvFieldReader.TryReadNumeric(row, "force", out var force));
        Assert.Equal(12.5, force);
    }

    [Fact]
    public void Quoted_newline_stays_in_the_cell()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("name,force\n\"line 1\nline 2\",12.5\n");
        Assert.True(CsvFieldReader.TryParse(bytes, out var row, out var error), error);
        Assert.Equal("line 1\nline 2", row["name"]);
    }

    [Fact]
    public void Unterminated_quoted_field_is_rejected()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("name\n\"unfinished");
        Assert.False(CsvFieldReader.TryParse(bytes, out _, out var error));
        Assert.Contains("CSV", error);
    }

    [Fact]
    public void Unit_text_is_not_a_number()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force\n12 kN\n");
        Assert.True(CsvFieldReader.TryParse(bytes, out var row, out _));
        Assert.False(CsvFieldReader.TryReadNumeric(row, "force", out _));
    }

    [Fact]
    public void Duplicate_header_is_rejected()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force,force\n1,2\n");
        Assert.False(CsvFieldReader.TryParse(bytes, out _, out var error));
        Assert.Contains("重复", error);
    }

    [Fact]
    public void List_headers_keeps_duplicate_names_for_diagnostics()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force,force,temp\n1,2,3\n");
        Assert.True(CsvFieldReader.TryListHeaders(bytes, out var headers, out var sampleRow, out var error), error);
        Assert.Equal(["force", "force", "temp"], headers.ToArray());
        Assert.Equal(["1", "2", "3"], sampleRow.ToArray());
    }

    [Fact]
    public void List_headers_returns_no_sample_row_when_only_the_header_exists()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force,temp\n");
        Assert.True(CsvFieldReader.TryListHeaders(bytes, out var headers, out var sampleRow, out var error), error);
        Assert.Equal(["force", "temp"], headers.ToArray());
        Assert.Empty(sampleRow);
    }

    [Theory]
    [InlineData("force,temp\n12\n", 2, 1)]
    [InlineData("force,temp\n12,34,56\n", 2, 3)]
    public void Column_count_mismatch_is_rejected_with_expected_and_actual_counts(
        string csv,
        int expected,
        int actual)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(csv);
        Assert.False(CsvFieldReader.TryParse(bytes, out _, out var error));
        Assert.Contains($"期望 {expected} 列", error);
        Assert.Contains($"实际 {actual} 列", error);
    }

    [Fact]
    public void Trailing_empty_cell_keeps_column_count_and_reads_as_empty_string()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force,temp\n12,\n");
        Assert.True(CsvFieldReader.TryParse(bytes, out var row, out var error), error);
        Assert.Equal(2, row.Count);
        Assert.Equal("12", row["force"]);
        Assert.Equal("", row["temp"]);
        Assert.False(CsvFieldReader.TryReadNumeric(row, "temp", out _));
    }

    [Fact]
    public void List_headers_does_not_reject_mismatched_column_count()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("force,temp\n12,34,56\n");
        Assert.True(CsvFieldReader.TryListHeaders(bytes, out var headers, out var sampleRow, out var error), error);
        Assert.Equal(["force", "temp"], headers.ToArray());
        Assert.Equal(["12", "34", "56"], sampleRow.ToArray());
    }
}
