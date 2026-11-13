// WPF pack-resource loading uses process-wide caches. The application has one
// UI dispatcher; overlapping independent STA test dispatchers are not a valid
// simulation and can race PackagePart stream bookkeeping during BAML loading.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
