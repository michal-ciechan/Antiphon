// Analyzer release tracking (RS2008) records the rules a NuGet package shipped in each version. These analyzers ship
// with the repository and are never packed; docs/testing-and-build.md "Repository analyzers" lists the rules. The land-graph
// precheck also refuses markdown AdditionalFiles, which release tracking needs.
[assembly: System.Diagnostics.CodeAnalysis.SuppressMessage("MicrosoftCodeAnalysisReleaseTracking", "RS2008",
    Justification = "Repository analyzers are not packaged; docs/testing-and-build.md lists the rules.")]
