// quiet_launch <program> <args...>: runs a program (a Godot window) and hands the keyboard focus back whenever
// it takes it, so a test run does not interrupt whoever is using the Mac. Passes the exit code on.
import AppKit

let arguments = CommandLine.arguments
let workspace = NSWorkspace.shared
var last = workspace.frontmostApplication
let child = Process()
child.executableURL = URL(fileURLWithPath: arguments[1])
child.arguments = Array(arguments.dropFirst(2))
signal(SIGTERM, SIG_IGN)
let onTerm = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
onTerm.setEventHandler { child.terminate() }
onTerm.resume()
try! child.run()
while child.isRunning {
    RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.02))
    guard let front = workspace.frontmostApplication else { continue }
    if front.processIdentifier == child.processIdentifier { last?.activate(options: []) } else { last = front }
}
exit(child.terminationStatus)
