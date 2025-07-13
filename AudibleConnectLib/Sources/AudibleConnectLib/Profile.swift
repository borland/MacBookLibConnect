import Foundation

public class DefaultTokenBearer : TokenBearer {
    
    public let refreshToken: String?
    
    public let accessToken: String
    
    public let expiration: Date
    
    public init(accessToken: String, refreshToken: String?, expiration: Date) {
        self.refreshToken = refreshToken
        self.accessToken = accessToken
        self.expiration = expiration
    }
    
    convenience init (accessToken: String, expiration: Date) {
        self.init(accessToken: accessToken, refreshToken: nil, expiration: expiration)
    }
}
