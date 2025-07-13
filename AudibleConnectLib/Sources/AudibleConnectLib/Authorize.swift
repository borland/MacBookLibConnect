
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
    
    let getTokenFunc: ConfigTokenDelegate
    let settings: IAuthorizeSettings
    
    public init(getTokenFunc: @escaping ConfigTokenDelegate, settings: IAuthorizeSettings) {
        self.getTokenFunc = getTokenFunc
        self.settings = settings
    }
    
    public func register(profile: Profile) async throws -> (success: Bool, profile: Profile) {
        
    }
}
