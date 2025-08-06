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

class DefaultProfile: Profile {
    var id: UInt = 0
    var preAmazon: Bool = false
    var region: Region
    var authorization: Authorization
    var token: TokenBearer
    var deviceInfo: DeviceInfo
    var customerInfo: CustomerInfo
    var cookies: [(String, String)] = []
    var privateKey: String = ""
    var adpToken: String = ""
    var storeAuthentCookie: String = ""

    var Authorization: Authorization { authorization }
    var Token: TokenBearer { token }
    var DeviceInfo: DeviceInfo { deviceInfo }
    var CustomerInfo: CustomerInfo { customerInfo }

    init() {}

    init(region: Region, token: TokenBearer, cookies: [(String, String)], serial: String) {
        self.region = region
        self.token = token
        self.cookies = cookies
        self.deviceInfo = DefaultDeviceInfo(type: "", name: "", serial: serial)
    }

    init(region: Region, authorization: Authorization, serial: String, preAmazonAccount: Bool) {
        self.region = region
        self.authorization = authorization
        self.deviceInfo = DefaultDeviceInfo(type: "", name: "", serial: serial)
        self.preAmazon = preAmazonAccount
    }

    func update(
        token: TokenBearer,
        cookies: [(String, String)],
        device: DeviceInfo,
        customer: CustomerInfo,
        privateKey: String,
        adpToken: String,
        storeAuthentCookie: String
    ) {
        self.token = token
        self.cookies = cookies
        self.deviceInfo = device
        self.customerInfo = customer
        self.privateKey = privateKey
        self.adpToken = adpToken
        self.storeAuthentCookie = storeAuthentCookie
    }

    func refresh(token: TokenBearer) {
        self.token.accessToken = token.accessToken
        self.token.expiration = token.expiration
    }
}

public struct DefaultDeviceInfo : DeviceInfo {
    public let type: String
    public let name: String
    public let serial: String
}
