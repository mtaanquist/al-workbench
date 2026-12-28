namespace ALWorkbench.Gateway.Core.TestRuns;

/// <summary>An app the container's artifact carries but has not published, such as Microsoft's Library Assert.</summary>
/// <param name="Path">Where the <c>.app</c> is inside the container.</param>
public sealed record ArtifactApp(Guid Id, string Name, string Publisher, Version Version, string Path, IReadOnlyList<Guid> Dependencies);

/// <summary>What has to be published from the artifact before the command's apps, in order; or why that cannot be done.</summary>
public sealed record TestFrameworkPlan(IReadOnlyList<ArtifactApp> Publish, IReadOnlyList<AppDependency> Missing);

/// <summary>
/// Works out which of Microsoft's test framework apps a test run has to publish from the
/// container's own artifact: everything the command's apps depend on, and everything that
/// depends on in turn, that is neither published in the container already nor one of the
/// command's apps. In dependency order, so each goes in after what it needs. Pure, so the
/// rule is tested without a container.
/// </summary>
public static class TestFrameworkPlanner
{
    /// <param name="commandApps">The command's apps with what each depends on.</param>
    /// <param name="published">Ids of the apps the container has published already.</param>
    /// <param name="artifact">The apps the artifact carries that may be published.</param>
    public static TestFrameworkPlan Plan(
        IReadOnlyList<(Guid Id, IReadOnlyList<AppDependency> Dependencies)> commandApps,
        IReadOnlySet<Guid> published,
        IReadOnlyList<ArtifactApp> artifact)
    {
        ArgumentNullException.ThrowIfNull(commandApps);
        ArgumentNullException.ThrowIfNull(published);
        ArgumentNullException.ThrowIfNull(artifact);

        // An artifact can carry one app in two folders; the newest wins.
        var available = artifact
            .GroupBy(a => a.Id)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Version).First());
        var ours = commandApps.Select(a => a.Id).ToHashSet();

        var order = new List<ArtifactApp>();
        var placed = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        var missing = new Dictionary<Guid, AppDependency>();

        void Visit(AppDependency dependency)
        {
            var id = dependency.Id;
            if (ours.Contains(id) || published.Contains(id) || placed.Contains(id)) return;
            if (!available.TryGetValue(id, out var app))
            {
                missing.TryAdd(id, dependency);
                return;
            }
            // A cycle among Microsoft's own apps would be a broken artifact; publishing
            // stops it with Business Central's own message rather than looping here.
            if (!visiting.Add(id)) return;
            foreach (var next in app.Dependencies)
            {
                var named = available.TryGetValue(next, out var known)
                    ? new AppDependency(next, known.Name, known.Publisher)
                    : new AppDependency(next, string.Empty, string.Empty);
                Visit(named);
            }
            visiting.Remove(id);
            placed.Add(id);
            order.Add(app);
        }

        foreach (var (_, dependencies) in commandApps)
        {
            foreach (var dependency in dependencies) Visit(dependency);
        }
        return new TestFrameworkPlan(order, missing.Values.ToList());
    }
}
