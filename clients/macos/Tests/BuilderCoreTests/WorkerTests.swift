@testable import BuilderCore
import Foundation
import os
import Security
import Testing

/// The fake docker of the end-to-end test.
private let fakeDocker = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
    .appendingPathComponent("../e2e/fake_docker.sh").standardized.path

/// Collects worker events and lets a handler act on the worker (the sink cannot capture it directly).
private final class Recorder: @unchecked Sendable {
    private let lines = OSAllocatedUnfairLock(initialState: [String]())
    nonisolated(unsafe) var worker: Worker?
    var output: String { lines.withLock { $0.joined() } }

    func sink(onEvent: @escaping @Sendable (WorkerEvent, Worker) -> Void) -> Worker.Sink {
        { [self] event in
            if case let .log(text, _) = event { lines.withLock { $0.append(text) } }
            if case let .result(text) = event { lines.withLock { $0.append("[result] \(text)\n") } }
            if let worker { onEvent(event, worker) }
        }
    }
}

/// A coordinator with one arm64 job (42) for `port`; `jobs/next` answers after `claimDelay`.
private func coordinator(port: String, claimDelay: TimeInterval = 0) -> (URLRequest, Data) -> (Int, Data) {
    var claimed = false
    return { request, _ in
        switch request.url?.path ?? "" {
        case "/api/client/token": return (200, StubbedNetworkTests.token)
        case "/api/client/me":
            return (
                200,
                Data(#"{"name":"n","platform":"arm64","portsRepo":{"url":"https://x/p.git","branch":"main"}}"#.utf8)
            )
        case "/api/client/jobs": return (200, Data(#"{"total":1}"#.utf8))
        case "/api/client/jobs/next":
            Thread.sleep(forTimeInterval: claimDelay)
            if claimed { return (204, Data()) }
            claimed = true
            return (200, Data(#"{"jobId":42,"portName":"\#(port)","version":"1.2","platform":"arm64","build":1}"#.utf8))
        case "/api/client/jobs/42/release": return (204, Data())
        case "/api/client/jobs/42/complete": return (200, Data(#"{"status":"Succeeded"}"#.utf8))
        default: return (200, Data("{}".utf8))
        }
    }
}

private func testSettings() throws -> Settings {
    var settings = Settings()
    settings.server = "http://stub"
    settings.clientId = "c1"
    settings.secret = "s"
    settings.dockerPath = fakeDocker
    settings.image = "renkuports-builder:test"
    settings.workDir = FileManager.default.temporaryDirectory.appendingPathComponent("WorkerTests-\(UUID().uuidString)")
        .path
    return settings
}

/// Starts a worker on the stub and waits for its loop to end.
private func runWorker(
    _ settings: Settings,
    busyRetryDelay: Duration = .seconds(30),
    onEvent: @escaping @Sendable (WorkerEvent, Worker) -> Void
) async -> Recorder {
    let recorder = Recorder()
    let worker = Worker(
        sink: recorder.sink(onEvent: onEvent),
        session: StubProtocol.session(),
        busyRetryDelay: busyRetryDelay
    )
    recorder.worker = worker
    await worker.start(settings)
    await worker.waitForExit()
    return recorder
}

private func jobPosts() -> [String] {
    StubProtocol.requests.map(\.path).filter { $0.hasPrefix("/api/client/jobs/42/") }.map { $0.replacingOccurrences(
        of: "/api/client/jobs/42/",
        with: ""
    ) }
}

extension StubbedNetworkTests {
    @Test func cancelAbortsADelayedRequest() async throws {
        StubProtocol.handler = { request, _ in
            if request.url?.path == "/api/client/token" { return (200, Self.token) }
            Thread.sleep(forTimeInterval: 1.5)
            return (200, Data(#"{"name":"n","platform":"arm64"}"#.utf8))
        }
        let api = StubProtocol.api()
        let started = ContinuousClock.now
        let request = Task { try await api.me() }
        try await Task.sleep(for: .milliseconds(200))
        await api.cancel()
        await #expect(throws: ApiError.self) { try await request.value }
        #expect(ContinuousClock.now - started < .seconds(1))
    }

    @Test func nonCancellableRequestsSurviveCancel() async throws {
        StubProtocol.handler = { request, _ in
            if request.url?.path == "/api/client/token" { return (200, Self.token) }
            Thread.sleep(forTimeInterval: 0.5)
            return (204, Data())
        }
        let api = StubProtocol.api()
        let request = Task { try await api.call("POST", "api/client/jobs/next", cancellable: false) }
        try await Task.sleep(for: .milliseconds(200))
        await api.cancel()
        #expect(try await request.value.isEmpty)
    }

    @Test func stopDuringTheClaimReleasesTheClaimedJob() async throws {
        StubProtocol.handler = coordinator(port: "libfoo", claimDelay: 0.5)
        var settings = try testSettings()
        settings.buildCommand = "/usr/bin/false"
        // The queue line comes right before the claim, so Stop lands while jobs/next is in flight.
        let recorder = await runWorker(settings) { event, worker in
            if case .queue = event { Task { await worker.stop() } }
        }
        #expect(jobPosts() == ["release"])
        let release = try JSONSerialization
            .jsonObject(with: StubProtocol.requests.last?.body ?? Data()) as? [String: String]
        #expect(release?["reason"] == "client stopped")
        #expect(!recorder.output.contains("running:"))
    }

    @Test func pauseDuringTheExit4WaitStillRetries() async throws {
        StubProtocol.handler = coordinator(port: "busyport")
        let recorder = try await runWorker(testSettings(), busyRetryDelay: .seconds(1)) { event, worker in
            if case let .log(text, _) = event, text.contains("retrying once") { Task { await worker.pause() } }
        }
        #expect(jobPosts() == ["packages", "complete"])
        #expect(recorder.output.components(separatedBy: "running: ").count == 3) // two docker runs
        #expect(recorder.output.contains("[result] busyport-1.2 (job 42): completed, 1 package(s), job Succeeded"))
    }

    @Test func stopDuringTheExit4WaitReleasesAtOnce() async throws {
        StubProtocol.handler = coordinator(port: "busyport")
        let started = ContinuousClock.now
        let recorder = try await runWorker(testSettings()) { event, worker in
            if case let .log(text, _) = event, text.contains("retrying once") { Task { await worker.stop() } }
        }
        #expect(ContinuousClock.now - started < .seconds(10)) // not the 30 s wait
        #expect(jobPosts() == ["release"])
        #expect(recorder.output.components(separatedBy: "running: ").count == 2) // one docker run
        #expect(recorder.output.contains("released: client stopped"))
    }

    /// Runs `port` without Pause or Stop; a worker that goes on claiming finds no second job and is stopped then.
    private func runUntilPausedOrIdle(
        _ settings: Settings,
        onEvent: @escaping @Sendable (WorkerEvent) -> Void = { _ in }
    ) async -> Recorder {
        await runWorker(settings, busyRetryDelay: .milliseconds(10)) { event, worker in
            onEvent(event)
            if case let .state(text) = event, text.contains("idle") { Task { await worker.stop() } }
        }
    }

    private func claims() -> Int { StubProtocol.requests.filter { $0.path == "/api/client/jobs/next" }.count }

    @Test(arguments: [
        (3, "infrastructure failure (exit 3)"),
        (4, "cache volume busy (exit 4)"),
        (5, "guest image missing or bad (exit 5); run Prepare"),
        (75, "the container was stopped (exit 75)"),
        (125, "docker failed (exit 125)"),
        (127, "docker failed (exit 127)"),
        (137, "docker failed (exit 137)"),
    ])
    func aJobGivenBackBecauseOfThisMachinePausesTheClient(code: Int, reason: String) async throws {
        StubProtocol.handler = coordinator(port: "exit\(code)")
        let recorder = try await runUntilPausedOrIdle(testSettings())
        #expect(jobPosts() == ["release"])
        #expect(claims() == 1)
        #expect(recorder.output.contains(" paused: \(reason)\n"))
    }

    @Test func aFailedBuildDoesNotPauseTheClient() async throws {
        StubProtocol.handler = coordinator(port: "failport")
        let recorder = try await runUntilPausedOrIdle(testSettings())
        #expect(jobPosts() == ["fail"])
        #expect(claims() == 2)
        #expect(!recorder.output.contains(" paused"))
    }

    @Test func anUnusableWorkDirectoryReleasesAndPauses() async throws {
        StubProtocol.handler = coordinator(port: "libfoo")
        let settings = try testSettings()
        try Data().write(to: URL(fileURLWithPath: settings.workDir)) // a file where the directory should be
        let recorder = await runUntilPausedOrIdle(settings)
        #expect(jobPosts() == ["release"])
        #expect(claims() == 1)
        #expect(recorder.output.contains(" paused: cannot use the work directory: "))
        #expect(!recorder.output.contains("running:"))
    }

    @Test func aDockerThatIsGoneReleasesAndPauses() async throws {
        StubProtocol.handler = coordinator(port: "libfoo")
        var settings = try testSettings()
        let docker = settings.workDir + "-docker"
        try FileManager.default.copyItem(atPath: fakeDocker, toPath: docker)
        settings.dockerPath = docker
        let recorder = await runUntilPausedOrIdle(settings) { event in
            if case .job(.some, _) = event { try? FileManager.default.removeItem(atPath: docker) }
        }
        #expect(jobPosts() == ["release"])
        #expect(claims() == 1)
        #expect(recorder.output.contains(" paused: docker not found\n"))
    }

    @Test func aRepeatBuildKeepsTheJobDirectoryButNotItsContents() async throws {
        let settings = try testSettings()
        let dir = URL(fileURLWithPath: settings.workDir).appendingPathComponent("job-42")
        let inode = { try FileManager.default.attributesOfItem(atPath: dir.path)[.systemFileNumber] as? Int }
        StubProtocol.handler = coordinator(port: "libfoo")
        _ = await runUntilPausedOrIdle(settings)
        let first = try inode()
        // What a crash during the first build would leave behind.
        let out = dir.appendingPathComponent("out")
        try FileManager.default.createDirectory(at: out, withIntermediateDirectories: true)
        try Data("stale".utf8).write(to: out.appendingPathComponent("stale-1-1-arm64.hpkg"))
        StubProtocol.handler = coordinator(port: "libfoo")
        _ = await runUntilPausedOrIdle(settings)
        #expect(jobPosts().suffix(2) == ["packages", "complete"])
        #expect(try inode() == first)
        #expect(try FileManager.default.contentsOfDirectory(atPath: dir.path) == ["build.log"])
        #expect(try !String(contentsOf: dir.appendingPathComponent("build.log"), encoding: .utf8).contains("stale"))
    }

    @Test(arguments: [("", "s", "client id"), ("c1", " ", "secret")])
    func startWithoutCredentialsDoesNotContactTheServer(id: String, secret: String, missing: String) async throws {
        StubProtocol.handler = coordinator(port: "libfoo")
        var settings = try testSettings()
        settings.clientId = id
        settings.secret = secret
        let recorder = await runUntilPausedOrIdle(settings)
        #expect(StubProtocol.requests.isEmpty)
        #expect(recorder.output.contains("not started: no \(missing) set"))
    }
}

// MARK: - Keychain

private enum KeychainProbe {
    static let service = "org.renkuos.PortsBuilder.tests.\(ProcessInfo.processInfo.processIdentifier)"

    /// Whether this process can write the login keychain (a locked keychain or a headless runner cannot).
    static let available: Bool = {
        do {
            try Keychain.saveSecret("probe", service: service)
            try Keychain.deleteSecret(service: service)
            return true
        } catch {
            return false
        }
    }()
}

@Test(.enabled(if: KeychainProbe.available, "the login keychain is not writable from this test runner"))
func keychainSavesReadsOverwritesAndDeletesTheSecret() throws {
    let service = KeychainProbe.service
    defer { try? Keychain.deleteSecret(service: service) }
    #expect(Keychain.readSecret(service: service) == nil)
    try Keychain.saveSecret("first", service: service)
    #expect(Keychain.readSecret(service: service) == "first")
    try Keychain.saveSecret("second ünïcode", service: service)
    #expect(Keychain.readSecret(service: service) == "second ünïcode")
    try Keychain.deleteSecret(service: service)
    #expect(Keychain.readSecret(service: service) == nil)
    try Keychain.deleteSecret(service: service) // deleting nothing is fine
    #expect(Keychain.readSecret(service: Keychain.defaultService + ".absent") == nil)
}
