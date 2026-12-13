import Foundation
import CoreGraphics
import Network

func isScreenLocked() -> Bool {
    guard let dict = CGSessionCopyCurrentDictionary() as? [String: Any] else { return false }
    return (dict["CGSSessionScreenIsLocked"] as? Bool) == true
}

let params = NWParameters.tcp
params.allowLocalEndpointReuse = true

let listener = try NWListener(using: params, on: 5951)
listener.newConnectionHandler = { conn in
    conn.start(queue: .global(qos: .userInteractive))
    let p = Process()
    p.executableURL = URL(fileURLWithPath: "/usr/bin/caffeinate")
    p.arguments = ["-u", "-d", "-t", "60"]
    try? p.run()
    DispatchQueue.global().asyncAfter(deadline: .now() + 0.4) {
        let msg = isScreenLocked() ? "LOCKED\n" : "OK\n"
        conn.send(content: Data(msg.utf8), completion: .contentProcessed { _ in
            conn.cancel()
        })
    }
}
listener.start(queue: .global())
RunLoop.main.run()
