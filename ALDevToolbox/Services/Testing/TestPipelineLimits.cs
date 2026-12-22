namespace ALDevToolbox.Services.Testing;

/// <summary>
/// The bounds of the "Test containers that run at once" site setting. Each test run
/// starts its own Business Central container on the test host, and one needs about
/// 8 GB of memory, so the ceiling is a large host rather than a theoretical limit.
/// See <c>.design/test-pipelines.md</c>.
/// </summary>
public static class TestPipelineLimits
{
    public const int MinContainers = 1;
    public const int MaxContainers = 8;
    public const int DefaultContainers = 2;
}
