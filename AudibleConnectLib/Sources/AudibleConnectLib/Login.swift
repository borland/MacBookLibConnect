import Foundation
import CryptoKit

class AudibleLogin {
    static let deviceType = "A2CZJZGLK2JJVM"
    
    var region: Region = .us
    var withPreAmazonUsername: Bool = false
    var codeVerifierB64: String = ""
    var codeChallengeB64: String = ""
    var serial: String = ""
    var clientId: String = ""
    
    func buildAuthUri(region: ERegion, withPreAmazonUsername: Bool) throws -> URL {
        Log(3, self, "reg=\(region), preAmznAccnt=\(withPreAmazonUsername)")
        self.region = region
        let locale = region.fromCountryCode()
        self.withPreAmazonUsername = withPreAmazonUsername
        
        // Only allow DE, US, UK
        if withPreAmazonUsername && !["de", "uk", "us"].contains(locale.countryCode) {
            throw NSError(domain: "AudibleLogin", code: 1, userInfo: [NSLocalizedDescriptionKey: "Login with username is only supported for DE, US and UK marketplaces!"])
        }
        
        serial = Self.buildDeviceSerial()
        clientId = Self.buildClientId(serial)
        codeVerifierB64 = Self.createCodeVerifier()
        codeChallengeB64 = Self.createSHA256CodeChallenge(codeVerifierB64)
        
        let baseUrl: String
        let returnTo: String
        let assocHandle: String
        let pageId: String
        
        if withPreAmazonUsername {
            baseUrl = "https://www.audible.\(locale.domain)/ap/signin"
            returnTo = "https://www.audible.\(locale.domain)/ap/maplanding"
            assocHandle = "amzn_audible_ios_lap_\(locale.countryCode)"
            pageId = "amzn_audible_ios_privatepool"
        } else {
            baseUrl = "https://www.amazon.\(locale.domain)/ap/signin"
            returnTo = "https://www.amazon.\(locale.domain)/ap/maplanding"
            assocHandle = "amzn_audible_ios_\(locale.countryCode)"
            pageId = "amzn_audible_ios"
        }
        
        let oauthParams: [(String, String)] = [
            ("openid.oa2.response_type", "code"),
            ("openid.oa2.code_challenge_method", "S256"),
            ("openid.oa2.code_challenge", codeChallengeB64),
            ("openid.return_to", returnTo),
            ("openid.assoc_handle", assocHandle),
            ("openid.identity", "http://specs.openid.net/auth/2.0/identifier_select"),
            ("pageId", pageId),
            ("accountStatusPolicy", "P1"),
            ("openid.claimed_id", "http://specs.openid.net/auth/2.0/identifier_select"),
            ("openid.mode", "checkid_setup"),
            ("openid.ns.oa2", "http://www.amazon.com/ap/ext/oauth/2"),
            ("openid.oa2.client_id", "device:\(clientId)"),
            ("openid.ns.pape", "http://specs.openid.net/extensions/pape/1.0"),
            ("marketPlaceId", locale.marketPlaceId),
            ("openid.oa2.scope", "device_auth_access"),
            ("forceMobileLayout", "true"),
            ("openid.ns", "http://specs.openid.net/auth/2.0"),
            ("openid.pape.max_auth_age", "0")
        ]
        
        let qs = oauthParams.toQueryString()
        guard let url = URL(string: "\(baseUrl)?\(qs)") else {
            throw NSError(domain: "AudibleLogin", code: 2, userInfo: [NSLocalizedDescriptionKey: "Could not construct URL!"])
        }
        return url
    }
    
    func parseExternalResponse(_ url: URL) -> Profile? {
        guard let authorization = Authorization.create(url) else { return nil }
        authorization.codeVerifier = codeVerifierB64
        return Profile(region: region, authorization: authorization, serial: serial, withPreAmazonUsername: withPreAmazonUsername)
    }
    
    // MARK: Internal helpers
    
    static func buildDeviceSerial() -> String {
        let guid = UUID().uuidString.replacingOccurrences(of: "-", with: "").uppercased()
        Log(3, AudibleLogin.self, guid)
        return guid
    }
    
    static func buildClientId(_ serial: String) -> String {
        let serialEx = "\(serial)#\(deviceType)"
        let data = serialEx.data(using: .ascii)!
        let hex = data.hexString
        Log(3, AudibleLogin.self, hex)
        return hex
    }
    
    static func createCodeVerifier() -> String {
        var bytes = [UInt8](repeating: 0, count: 32)
        _ = SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes)
        let data = Data(bytes)
        let codeVerifier = data.base64URLEncodedString()
        return codeVerifier
    }
    
    static func createSHA256CodeChallenge(_ codeVerifier: String) -> String {
        guard let verifierData = Data(base64URLEncoded: codeVerifier) else { return "" }
        let hash = SHA256.hash(data: verifierData)
        let hashData = Data(hash)
        return hashData.base64URLEncodedString()
    }
}

// MARK: - Helper Extensions

extension Sequence where Element == (String, String) {
    func toQueryString() -> String {
        self.map { key, value in
            let eK = key.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
            let eV = value.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed) ?? ""
            return "\(eK)=\(eV)"
        }.joined(separator: "&")
    }
}

extension Data {
    var hexString: String {
        map { String(format: "%02X", $0) }.joined()
    }
    
    func base64URLEncodedString() -> String {
        return self.base64EncodedString()
            // Replace Base64URL encoding
            .replacingOccurrences(of: "+", with: "-")
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "=", with: "")
    }
    
    init?(base64URLEncoded base64: String) {
        // Restore Base64 padding if necessary
        let pad = 4 - base64.count % 4
        let padded = base64
            .replacingOccurrences(of: "-", with: "+")
            .replacingOccurrences(of: "_", with: "/")
            + String(repeating: "=", count: pad < 4 ? pad : 0)
        self.init(base64Encoded: padded)
    }
}
