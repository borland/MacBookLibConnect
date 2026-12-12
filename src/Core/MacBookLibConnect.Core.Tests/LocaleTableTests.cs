// Plan Task 12 — ERegion / locale-table spot checks (checklist: "ERegion/locale table spot
// checks"). The table in Core/ConnectLib/Localization.cs is a verbatim port of
// src/Connect.lib.core/Localization.cs (diff-verified 2026-12-12 — identical entries); these
// tests pin every row against the original's values, and the ERegion declaration order/
// underlying values (CommonTypes.lib.core/Enums.cs, also verbatim) that the persisted JSON
// paths rely on (Configuration.json writes ERegion as a STRING via ConnectFileJsonContext;
// the encrypt/decrypt blob writes it as a NUMBER via ConnectProfileBlobJsonContext — both
// depend on the declaration order matching the original).
using core.audiamus.common;
using core.audiamus.connect;
using Xunit;

namespace MacBookLibConnect.Core.Tests;

public class LocaleTableTests {

  [Fact]
  public void ERegion_DeclarationOrderAndUnderlyingValues_MatchOriginal () {
    // original src/CommonTypes.lib.core/Enums.cs declaration order:
    // de, us, uk, fr, ca, it, au, in, jp, es, br
    ERegion [] values = Enum.GetValues<ERegion> ();
    Assert.Equal (new [] {
        ERegion.de, ERegion.us, ERegion.uk, ERegion.fr, ERegion.ca, ERegion.it,
        ERegion.au, ERegion.@in, ERegion.jp, ERegion.es, ERegion.br }, values);

    // contiguous 0..10 in declaration order — the numeric-enum blob path and any persisted
    // integer depend on this
    for (int i = 0; i < values.Length; i++)
      Assert.Equal (i, (int) values [i]);
  }

  [Theory]
  // every row of the original Localization.cs LocaleTemplates table (region, domain, marketplace id)
  [InlineData (ERegion.de, "de", "AN7V1F1VY261K")]
  [InlineData (ERegion.us, "com", "AF2M0KC94RCEA")]
  [InlineData (ERegion.uk, "co.uk", "A2I9A3Q2GNFNGQ")]
  [InlineData (ERegion.fr, "fr", "A2728XDNODOQ8T")]
  [InlineData (ERegion.ca, "ca", "A2CQZ5RBY40XE")]
  [InlineData (ERegion.it, "it", "A2N7FU2W2BU2ZC")]
  [InlineData (ERegion.au, "com.au", "AN7EY7DTAW63G")]
  [InlineData (ERegion.@in, "in", "AJO3FBRUE6J4S")]
  [InlineData (ERegion.jp, "co.jp", "A1QAP3MOU4173J")]
  [InlineData (ERegion.es, "es", "ALMIKO4SZCSAR")]
  [InlineData (ERegion.br, "com.br", "A10J1VAYUDTYRN")]
  public void FromCountryCode_ReturnsOriginalLocaleTableRow (
      ERegion region, string domain, string marketPlaceId) {
    ILocale locale = region.FromCountryCode ();

    Assert.NotNull (locale);
    Assert.Equal (region, locale.CountryCode);
    Assert.Equal (domain, locale.Domain);
    Assert.Equal (marketPlaceId, locale.MarketPlaceId);
  }
}