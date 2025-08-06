import Foundation

extension HTTPURLResponse {
    /// Throws if the HTTP status code is not 2XX.
    func ensureSuccessStatusCode() throws {
        guard (200...299).contains(self.statusCode) else {
            throw HTTPError.statusCode(self.statusCode, self)
        }
    }
}

enum HTTPError: Error, LocalizedError {
    case statusCode(Int, HTTPURLResponse)
    
    var errorDescription: String? {
        switch self {
        case .statusCode(let code, let response):
            return "HTTP request failed with status \(code): \(HTTPURLResponse.localizedString(forStatusCode: code)) (URL: \(response.url?.absoluteString ?? "unknown"))"
        }
    }
}
