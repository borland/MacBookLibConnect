import Foundation

protocol Locale {
    var countryCode: Region { get }
    var domain: String { get }
    var marketPlaceId: String { get }
}

struct LocaleTemplate: Locale, Sendable {
    let countryCode: Region
    let domain: String
    let marketPlaceId: String
}

struct LocaleCreator {
    static let templates: [Region: LocaleTemplate] = [
        .de: LocaleTemplate(countryCode: .de, domain: "de", marketPlaceId: "AN7V1F1VY261K"),
        .us: LocaleTemplate(countryCode: .us, domain: "com", marketPlaceId: "AF2M0KC94RCEA"),
        .uk: LocaleTemplate(countryCode: .uk, domain: "co.uk", marketPlaceId: "A2I9A3Q2GNFNGQ"),
        .fr: LocaleTemplate(countryCode: .fr, domain: "fr", marketPlaceId: "A2728XDNODOQ8T"),
        .ca: LocaleTemplate(countryCode: .ca, domain: "ca", marketPlaceId: "A2CQZ5RBY40XE"),
        .it: LocaleTemplate(countryCode: .it, domain: "it", marketPlaceId: "A2N7FU2W2BU2ZC"),
        .au: LocaleTemplate(countryCode: .au, domain: "com.au", marketPlaceId: "AN7EY7DTAW63G"),
        .IN: LocaleTemplate(countryCode: .IN, domain: "in", marketPlaceId: "AJO3FBRUE6J4S"),
        .jp: LocaleTemplate(countryCode: .jp, domain: "co.jp", marketPlaceId: "A1QAP3MOU4173J"),
        .es: LocaleTemplate(countryCode: .es, domain: "es", marketPlaceId: "ALMIKO4SZCSAR"),
        .br: LocaleTemplate(countryCode: .br, domain: "com.br", marketPlaceId: "A10J1VAYUDTYRN"),
    ]
}

extension Region {
    func locale() -> Locale {
        // there must be a template for each enum value else crash
        LocaleCreator.templates[self]!
    }
}
