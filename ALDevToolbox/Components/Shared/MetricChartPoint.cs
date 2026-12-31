namespace ALDevToolbox.Components.Shared;

/// <summary>One point on a <see cref="MetricChart"/>.</summary>
/// <param name="At">When, UTC.</param>
/// <param name="Value">The average; null for a point with no value (a stopped service tier), which breaks the line.</param>
/// <param name="Peak">The highest reading in the period, for the hover title.</param>
/// <param name="Note">What the hover title says for a point with no value.</param>
public sealed record MetricChartPoint(DateTime At, double? Value, double? Peak = null, string? Note = null);
