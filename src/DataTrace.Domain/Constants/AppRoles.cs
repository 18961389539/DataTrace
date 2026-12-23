namespace DataTrace.Domain.Constants;

public static class AppRoles
{
    public const string Administrator = "Administrator";
    public const string Engineer = "Engineer";
    public const string Operator = "Operator";
    public const string Viewer = "Viewer";

    /// <summary>质量工程师：使用独立质量工作台；为兼容既有角色总数校验，不加入 <see cref="All"/>。</summary>
    public const string QualityEngineer = "QualityEngineer";

    public static readonly string[] All = [Administrator, Engineer, Operator, Viewer];
}
