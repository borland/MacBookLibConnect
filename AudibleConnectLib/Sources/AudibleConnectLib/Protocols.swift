import Foundation

public enum Region: String, Sendable {
    case de
    case us
    case uk
    case fr
    case ca
    case it
    case au
    case IN = "in" // reserved word
    case jp
    case es
    case br
}

public protocol Profile {
    var id: UInt64 { get }
    var preAmazon: Bool { get }
    var region: Region { get }
    var authorization: Authorization { get }
    var customerInfo: CustomerInfo { get }
    var deviceInfo: DeviceInfo { get }
    var token: TokenBearer { get }
    var cookies: [(String, String)] { get }
    var privateKey: String { get }
    var adpToken: String { get }
    var storeAuthentCookie: String { get }
    
    func refresh(token: DefaultTokenBearer)
}

public protocol Authorization {
    var authorizationCode: String { get }
    var codeVerifier: String { get }
}

public protocol CustomerInfo {
    var name: String { get }
    var accountId: String { get }
}

public protocol ProfileKey {
    var id: UInt32 { get }
    var region: Region { get }
    var accountId: String { get }
}

public protocol TokenBearer {
    var accessToken: String { get }
    var refreshToken: String? { get }
    var expiration: Date { get }
}

public protocol DeviceInfo {
    var type: String { get }
    var name: String { get }
    var serial: String { get set }
}
