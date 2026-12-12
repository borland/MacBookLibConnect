// Ported from src/BooksDatabase.core/InternalsVisible.cs — the original granted internals to
// "DynamicProxyGenAssembly2" (Castle.Core dynamic-proxy assembly used by the EF lazy-loading
// proxies, Microsoft.EntityFrameworkCore.Proxies / BookDbContextLazyLoad). That attribute is kept
// verbatim for fidelity although it is a no-op in the port (Q1: EF Core and Castle proxies are
// gone; the hand-rolled SQLite layer eager-loads instead). Added: MacBookLibConnect.Core.Tests,
// so the fidelity tests can reach `internal` members (e.g. BookDatabaseSchema.Migrations,
// PseudoAsin, entity internal Id setters) — same pattern ConnectLib will use in Task 7.
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo ("DynamicProxyGenAssembly2")]
[assembly: InternalsVisibleTo ("MacBookLibConnect.Core.Tests")]