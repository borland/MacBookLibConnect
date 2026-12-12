using System;
using System.Text.Json;
using core.audiamus.adb.json;

namespace MacBookLibConnect.Core.Tests;

/// <summary>
/// Plan Task 2 acceptance test: a trivial hand-written LibraryResponse fixture
/// deserialized through the new source-generated AudibleJsonContext, plus a
/// round-trip through the ported Serialization&lt;T&gt; API (Deserialize/Serialize).
/// </summary>
public class AudibleJsonTests
{
    private const string LibraryFixture = """
        {
          "items": [
            {
              "asin": "B0TESTASIN1",
              "title": "Test Book",
              "runtime_length_min": 42,
              "purchase_date": "2024-01-02T03:04:05Z",
              "product_images": { "500": "https://example.invalid/500.jpg" }
            }
          ],
          "response_groups": ["product_attrs", "offers"]
        }
        """;

    [Fact]
    public void LibraryResponse_RoundTrips_ThroughSourceGeneratedContext ()
    {
        // 1) Deserialize the fixture through the source-generated context.
        var response = JsonSerializer.Deserialize (LibraryFixture,
            AudibleJsonContext.Default.LibraryResponse);
        Assert.NotNull (response);
        Assert.NotNull (response!.items);
        Assert.Single (response.items);

        var item = response.items[0];
        Assert.Equal ("B0TESTASIN1", item.asin);
        Assert.Equal ("Test Book", item.title);
        Assert.Equal (42, item.runtime_length_min);
        Assert.Equal (new DateTime (2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), item.purchase_date);
        Assert.Equal ("https://example.invalid/500.jpg", item.product_images._500);
        Assert.Equal (new[] { "product_attrs", "offers" }, response.response_groups);

        // 2) Through the ported Serialization<T> API (static Deserialize, instance
        //    Serialize) — these now route through AudibleJsonContext internally.
        var viaPortedApi = LibraryResponse.Deserialize (LibraryFixture);
        Assert.NotNull (viaPortedApi);
        Assert.Equal ("B0TESTASIN1", viaPortedApi.items[0].asin);

        // 3) Round-trip: serialize (indented, per the original options) and
        //    re-deserialize through the same context; fields must survive.
        string json = viaPortedApi.Serialize ();
        Assert.True (json.Contains ('\n') || json.Contains ('\r'),
            "Serialize() should write indented JSON (WriteIndented=true in the original options)");
        // Original options had DefaultIgnoreCondition=WhenWritingNull: null-valued
        // properties (e.g. subtitle) must be omitted from the output.
        Assert.DoesNotContain ("subtitle", json);

        var again = JsonSerializer.Deserialize (json, AudibleJsonContext.Default.LibraryResponse);
        Assert.NotNull (again);
        Assert.Equal ("B0TESTASIN1", again!.items[0].asin);
        Assert.Equal ("Test Book", again.items[0].title);
        Assert.Equal (42, again.items[0].runtime_length_min);
        Assert.Equal (new DateTime (2024, 1, 2, 3, 4, 5, DateTimeKind.Utc), again.items[0].purchase_date);
        Assert.Equal (new[] { "product_attrs", "offers" }, again.response_groups);
    }
}