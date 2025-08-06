import Foundation

public class Authorize {
    public static let HTTP_AUTHORITY_AMZN = "https://api.amazon."
    public static let HTTP_AUTHORITY_ADBL = "https://api.audible."
    public static let HTTP_PATH_REGISTER = "/auth/register"
    public static let HTTP_PATH_DEREGISTER = "/auth/deregister"
    public static let HTTP_PATH_TOKEN = "/auth/token"

    public static let IOS_VERSION = "15.0.0"
    public static let APP_VERSION = "3.56.2"
    public static let SOFTWARE_VERSION = "35602678"
    public static let APP_NAME = "Audible"
    
    let log: Logger
    let getTokenFunc: ConfigTokenDelegate
    let settings: IAuthorizeSettings
    
    public init(log: Logger, getTokenFunc: @escaping ConfigTokenDelegate, settings: IAuthorizeSettings) {
        self.log = log
        self.getTokenFunc = getTokenFunc
        self.settings = settings
    }
    
    public func register(profile: Profile) async throws -> (success: Bool, profile: Profile?) {
        let request = buildRegisterRequest(profile: profile)
        let session = httpClient(for: profile)
                
        let (data, response) = try await session.data(for: request)
        try (response as? HTTPURLResponse)?.ensureSuccessStatusCode()
        
        let content = String(data: data, encoding: .utf8) ?? ""
        return await addProfileToConfig(profile: profile, content: content)
    }
    
    // Internal for testability
    func addProfileToConfig(profile: Profile, content: String) async -> (Bool, Profile?) {
        let succeeded = updateProfile(profile, content)
        guard succeeded else { return (false, nil) }
        await readConfigurationAsync()
        let prevProfile = Configuration.addOrReplace(profile)
        await writeConfigurationAsync()
        return (true, prevProfile)
    }
        
    func deregisterAsync(profile: Profile) async -> Bool {
        ensureHttpClient(for: profile)
        do {
            try await refreshTokenAsync(profile: profile)
            let request = buildDeregisterRequest(profile: profile)
            let session = httpClient(for: profile)

            let (_, response) = try await session.data(for: request)
            try (response as? HTTPURLResponse)?.ensureSuccessStatusCode()
            return true
        } catch {
            log.error("\(error)")
            return false
        }
    }

    func removeProfileAsync(forKey key: ProfileKey) async -> EAuthorizeResult {
        log.info("\(key)")
        let profile = Configuration.remove(key)
        guard profile != nil else { return .removeProfileFailed }
        await writeConfigurationAsync()
        // TODO: test calling deregisterAsync if desired
        // let succeeded = await deregisterAsync(profile: profile!)
        // return succeeded ? .succ : .deregistrationFailed
        return .succ
    }

    func writeConfigurationAsync() async {
        Log(3, self)
        guard let configuration = Configuration else { return }
        let result = GetTokenFunc?()
        let existed = configuration.existed
        await configuration.writeAsync(result?.token)
        if !existed && (result?.weak ?? false) {
            WeakConfigEncryptionCallback?()
        }
    }
     
    import Foundation

    // MARK: - HTTP Client Management

    // Pseudo-singletons for client sessions (must be thread safe if used concurrently!)
    var httpClientAmazon: URLSession?
    var httpClientAudible: URLSession?

    func httpClient(for profile: Profile) -> URLSession {
        return profile.preAmazon ? (httpClientAudible ?? URLSession.shared) : (httpClientAmazon ?? URLSession.shared)
    }

    func ensureHttpClient(for profile: Profile) {
        let domain = profile.region.locale().domain
        httpClientAmazon = ensureHttpClient(authority: HTTP_AUTHORITY_AMZN, existing: httpClientAmazon, domain: domain)
        httpClientAudible = ensureHttpClient(authority: HTTP_AUTHORITY_ADBL, existing: httpClientAudible, domain: domain)
    }

    private func ensureHttpClient(authority: String, existing: URLSession?, domain: String) -> URLSession {
        guard let url = URL(string: authority + domain) else { return URLSession.shared }
        if let existing = existing, let base = existing.configuration.httpAdditionalHeaders?["baseUri"] as? String, base == url.absoluteString {
            // Assume we've stored base url in session config for comparison (pseudo-code!)
            return existing
        }
        // In the absence of a direct analog to instantiating new HttpClient, re-create session.
        let config = URLSessionConfiguration.default
        config.httpAdditionalHeaders = ["baseUri": url.absoluteString]
        // Setup cookies, if needed, etc.
        return URLSession(configuration: config)
    }

    func refreshTokenAsync(profile: Profile) async {
        guard let profile = profile as? Profile else { return }
        do {
            let fiveMinutes: TimeInterval = 5 * 60
            guard Date() > profile.token.expiration.addingTimeInterval(-fiveMinutes) else { return }
            log.info("from server")
            let request = buildRefreshRequest(profile: profile)
            let session = httpClient(for: profile)
            _ = try await session.logAsync(request: request, level: 4, who: self)
            let (data, response) = try await session.data(for: request)
            try (response as? HTTPURLResponse)?.ensureSuccessStatusCode()
            if let content = String(data: data, encoding: .utf8) {
                refreshToken(profile: profile, json: content)
            }
        } catch {
            log.error("\(error)")
        }
    }

    func buildRefreshRequest(profile: Profile) -> URLRequest {
        // Build the refresh token POST as urlencoded form
        var url = HTTP_PATH_TOKEN // Relative!
        if !url.hasPrefix("http") { url = "https://example.com\(url)" } // For testing
        var request = URLRequest(url: URL(string: url)!)
        request.httpMethod = "POST"
        let form: [String: String] = [
            "app_name": APP_NAME,
            "app_version": APP_VERSION,
            "source_token": profile.token.refreshToken,
            "requested_token_type": "access_token",
            "source_token_type": "refresh_token"
        ]
        request.setFormURLEncodedBody(form)
        request.setValue(httpClient(for: profile).configuration.httpAdditionalHeaders?["baseUri"] as? String ?? "", forHTTPHeaderField: "x-amzn-identity-auth-domain")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        return request
    }

    // Helper for application/x-www-form-urlencoded
    extension URLRequest {
        mutating func setFormURLEncodedBody(_ dict: [String: String]) {
            let components = dict.map { "\($0.key.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed)!)=\($0.value.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed)!)" }
            let bodyString = components.joined(separator: "&")
            self.httpBody = bodyString.data(using: .utf8)
            self.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        }
    }

    // MARK: - Profile Registration and Deregistration

    func buildRegisterRequest(profile: Profile) -> URLRequest {
        var req = URLRequest(url: URL(string: HTTP_PATH_REGISTER)!) // Adjust to absolute if needed
        req.httpMethod = "POST"
        let locale = profile.region.fromCountryCode()
        let jsonBody = buildRegisterBody(profile: profile, locale: locale)
        req.httpBody = jsonBody.data(using: .utf8)
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        return req
    }

    func buildDeregisterRequest(profile: Profile) -> URLRequest {
        var req = URLRequest(url: URL(string: HTTP_PATH_DEREGISTER)!) // Adjust to absolute if needed
        req.httpMethod = "POST"
        req.setFormURLEncodedBody(["deregister_all_existing_accounts": "false"])
        req.setValue("Bearer \(profile.token.accessToken)", forHTTPHeaderField: "Authorization")
        req.setValue("application/json", forHTTPHeaderField: "Accept")
        return req
    }

    func buildRegisterBody(profile: Profile, locale: ILocale) -> String {
        let dict: [String: Any] = [
            "requested_token_type": ["bearer", "mac_dms", "website_cookies", "store_authentication_cookie"],
            "cookies": [
                "website_cookies": [],
                "domain": ".amazon.\(locale.domain)"
            ],
            "registration_data": [
                "domain": "Device",
                "app_version": APP_VERSION,
                "device_serial": profile.deviceInfo.serial,
                "device_type": AudibleLogin.DEVICE_TYPE,
                "device_name": "%FIRST_NAME%%FIRST_NAME_POSSESSIVE_STRING%%DUPE_STRATEGY_1ST%Audible for iPhone",
                "os_version": IOS_VERSION,
                "software_version": SOFTWARE_VERSION,
                "device_model": "iPhone",
                "app_name": APP_NAME
            ],
            "auth_data": [
                "client_id": AudibleLogin.buildClientId(profile.deviceInfo.serial),
                "authorization_code": profile.authorization.authorizationCode,
                "code_verifier": profile.authorization.codeVerifier,
                "code_algorithm": "SHA-256",
                "client_domain": "DeviceLegacy"
            ],
            "requested_extensions": ["device_info", "customer_info"]
        ]
        let jsonData = try! JSONSerialization.data(withJSONObject: dict, options: [])
        return String(data: jsonData, encoding: .utf8)!
    }

    // MARK: - Update/Parse Profile

    func updateProfile(profile: Profile, json: String) -> Bool {
        do {
            // Optional: Logging and debug write temp
            struct RegistrationResponse: Decodable { /* Mirror your JSON structure! */ }
            let data = json.data(using: .utf8)!
            let result = try JSONDecoder().decode(RegistrationResponse.self, from: data)
            // Unpack and update your Profile instance similar to C#
            // profile.update(...)
            return true
        } catch {
            Log(1, self, "\(error)")
            return false
        }
    }

    func refreshToken(profile: Profile, json: String) {
        do {
            // Simplified for brevity
            struct TokenResponse: Decodable {
                let access_token: String
                let expires_in: Int
            }
            let data = json.data(using: .utf8)!
            let response = try JSONDecoder().decode(TokenResponse.self, from: data)
            let expiration = Date().addingTimeInterval(TimeInterval(response.expires_in))
            let bearer = TokenBearer(accessToken: response.access_token, expiration: expiration)
            profile.refresh(bearer: bearer)
        } catch {
            Log(1, self, "\(error)")
        }
    }

    // MARK: - Configuration Async

    func getRegisteredProfilesAsync() async -> [IProfile] {
        if Configuration == nil { await readConfigurationAsync() }
        return Configuration.getSorted()
    }

    func readConfigurationAsync() async {
        let _ = LogGuard(3, self)
        guard Configuration == nil else { return }
        Configuration = ConfigurationType()
        await readConfigAsync(enforce: false)
        if Configuration.isEncrypted {
            await readConfigAsync(enforce: true)
        }
        func readConfigAsync(enforce: Bool) async {
            let cfgToken = GetTokenFunc?(enforce)
            await Configuration.readAsync(token: cfgToken?.token)
        }
    }

    // ...Misc constants etc...
    let APP_NAME = "MyApp"
    let APP_VERSION = "2.0"
    let HTTP_PATH_TOKEN = "/token"
    let HTTP_AUTHORITY_AMZN = "https://api.amazon."
    let HTTP_AUTHORITY_ADBL = "https://api.audible."
    let HTTP_PATH_REGISTER = "https://api.example.com/register"
    let HTTP_PATH_DEREGISTER = "https://api.example.com/deregister"
    let IOS_VERSION = "17.0"
    let SOFTWARE_VERSION = "2.0"
}
