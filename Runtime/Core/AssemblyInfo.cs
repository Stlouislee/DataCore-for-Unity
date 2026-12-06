using System.Runtime.CompilerServices;

// Providers and the composition layer share Core's reference implementations (value
// comparison, predicate evaluation) so that pushed-down execution can be checked against them.
[assembly: InternalsVisibleTo("AroAro.DataCore.LiteDb")]
[assembly: InternalsVisibleTo("AroAro.DataCore.Runtime")]
[assembly: InternalsVisibleTo("AroAro.DataCore.Unity")]
[assembly: InternalsVisibleTo("AroAro.DataCore.Editor")]
[assembly: InternalsVisibleTo("AroAro.DataCore.Tests")]
[assembly: InternalsVisibleTo("DataCore.Tests")]
