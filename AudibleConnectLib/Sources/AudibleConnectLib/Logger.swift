// Host application must implement this
public protocol Logger {
    func log(_ lvl: LogLevel, _ msg: @autoclosure () -> String)
}

public enum LogLevel : Int32 {
    case debug = 4, info = 3 , warning = 2, error = 1
}

public extension Logger {
    func info(_ msg: @autoclosure () -> String) {
        self.log(.info, msg())
    }
    
    func warn(_ msg: @autoclosure () -> String) {
        self.log(.warning, msg())
    }
    
    func error(_ msg: @autoclosure () -> String) {
        self.log(.error, msg())
    }
}
