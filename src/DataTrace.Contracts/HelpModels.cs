namespace DataTrace.Contracts;

/// <summary>概念 tooltip 的三段式文案：是什么、怎么算、有什么影响。</summary>
public sealed record HelpTopic(string Title, string How, string Impact);

/// <summary>页面级使用说明的一节：小标题 + 若干段说明。</summary>
public sealed record PageHelpSection(string Title, IReadOnlyList<string> Paragraphs);
