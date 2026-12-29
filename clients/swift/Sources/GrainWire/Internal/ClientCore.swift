#if canImport(FoundationEssentials)
import FoundationEssentials
#else
import Foundation
#endif
import Synchronization

/// The state of a client, and everything that changes it. ``GrainWireClient``, ``Room`` and ``UserChannel`` are what the app
/// sees of it.
///
/// It runs on its own ``Lane``, in the order in which work was posted. It never waits there, and calls none of the app's code.
actor ClientCore {
    /// What the app may read at any time, from any thread.
    struct Values {
        var state = ClientState.disconnected
        var playerID: String?
        /// Whether the server of the current connection offers a user channel.
        var userChannelOffered = false
    }

    typealias StateFunction = @Sendable (ClientState) async throws -> Void

    /// How many commands may wait for a reply at the same time, and how many pages of a room's history.
    static let maxPending = 1000

    /// How many of the app's messages a connection takes while the ones before them wait for the network or the server.
    private static let maxUnsent = 1000

    /// How long a leave waits for its reply, in milliseconds.
    static let leaveTimeout = 5_000

    /// How long a command of which one copy was refused waits for the reply to a copy that was sent on an earlier connection, in
    /// milliseconds. A gateway passes such a reply on to the connection after it, but only when it still can.
    private static let lateReplyWait = 3_000

    nonisolated let lane: any Lane
    nonisolated let settings: Settings
    nonisolated let published = Mutex(Values())
    let transport: any Transport

    /// Where the app's code runs that does not say so itself, and the client's own that waits. Nil for Swift's own threads.
    let appExecutor: (any TaskExecutor)?
    private let handlerExecutor: (any TaskExecutor)?

    /// A number from 0 up to 1, for the spread of the reconnects.
    let jitter: @Sendable () -> Double

    private(set) lazy var handlers = HandlerQueue(
        limit: settings.maxPendingHandlerCalls,
        maxBytes: settings.maxWaitingBytes,
        executor: handlerExecutor,
        onError: settings.onHandlerError,
        onCaughtUp: { [weak self] in self?.post { $0.handlersCaughtUp() } })

    var rooms: [String: RoomState] = [:]
    var joining: [String: JoinOperation] = [:]
    var pending: [String: PendingRequest] = [:]
    var pendingCommands = 0
    var requestCount = 0
    var stateHandlers: [Handler<StateFunction>] = []
    var state = ClientState.disconnected

    /// The user channel. It exists from the start, so that the app can add its handlers before the first connection; it is in
    /// `rooms` from the first connection whose server offers it.
    nonisolated let userRoom: LaneBound<RoomState>
    var userChannelOffered = false

    // The connection; see ClientCore+Connection.

    /// The connection there is, or that is being made, and the number of the attempt that makes it. What arrives on another is
    /// left out.
    var connection: (id: Int, any TransportConnection)?
    var starting: Outcome<Void>?
    var startTimer: (any LaneTimer)?
    /// The attempt to connect that is under way; nil when there is none.
    var attempt: ConnectAttempt?
    var attemptCount = 0
    /// The wait before the next attempt; nil when there is none.
    var reconnectTimer: (any LaneTimer)?
    var reconnectDelay: Int
    /// When the current connection was made; nil while there is none.
    var connectedAt: Int?
    /// The highest QoS the server of the current connection takes.
    var serverMaxQoS = 2
    var connectionCheck: ConnectionCheck?

    /// The one timer for everything that waits (requests, rooms), and the moment it is set for.
    var wakeTimer: (any LaneTimer)?
    var wakeAt = 0

    init(
        settings: Settings,
        transport: any Transport,
        lane: any Lane,
        appExecutor: (any TaskExecutor)? = nil,
        handlerExecutor: (any TaskExecutor)? = nil,
        jitter: @escaping @Sendable () -> Double = { .random(in: 0..<1) }
    ) {
        self.settings = settings
        self.transport = transport
        self.lane = lane
        self.appExecutor = appExecutor
        self.handlerExecutor = handlerExecutor ?? appExecutor
        self.jitter = jitter
        reconnectDelay = settings.reconnectDelay
        let key = "\(Wire.userChannelType)/\(Wire.userChannelID)"
        userRoom = LaneBound(RoomState(key: key, isPermanent: true, settings: settings, now: lane.now()))
    }

    nonisolated var unownedExecutor: UnownedSerialExecutor { lane.asUnownedSerialExecutor() }

    /// Runs `work` on the lane after everything that was posted before it.
    nonisolated func post(_ work: @escaping @Sendable (isolated ClientCore) -> Void) {
        lane.post { self.assumeIsolated { work($0) } }
    }

    /// Runs `work` on the lane once this many milliseconds have passed.
    func post(after milliseconds: Int, _ work: @escaping @Sendable (isolated ClientCore) -> Void) -> any LaneTimer {
        lane.post(after: milliseconds) { self.assumeIsolated { work($0) } }
    }

    var now: Int { lane.now() }

    var isConnected: Bool { state == .connected }

    // MARK: - Requests

    /// Sends a request, and calls `done` once when it is over; that can be before this returns. A command is held back until its
    /// room is joined. For `refused`, see `PendingRequest`.
    @discardableResult
    func request(
        _ kind: PendingRequest.Kind,
        room: String,
        path: String,
        body: JSONBody = JSONBody(),
        timeout: Int,
        refused: ((ReplyMessage) -> Void)? = nil,
        done: @escaping (Result<ReplyMessage, any Error>) -> Void
    ) -> PendingRequest {
        let cmd = newID()
        var body = body
        body.put("cmd", cmd)
        requestCount += 1
        let request = PendingRequest(
            cmd: cmd, order: requestCount, kind: kind, room: room, topic: "rooms/\(room)/\(path)", payload: body.data,
            deadline: now + timeout, lastSentAt: now, refused: refused, done: done)
        if !isConnected, kind != .join {
            done(.failure(GrainWireError.notConnected))
            return request
        }
        if kind == .command, pendingCommands >= Self.maxPending {
            let message = "\(Self.maxPending) requests are waiting for a reply already. This one was not sent."
            done(.failure(GrainWireError.notSent(message)))
            return request
        }

        pending[cmd] = request
        if kind == .command { pendingCommands += 1 }
        wake(by: request.deadline)
        // A command this connection will never take is not kept waiting: publishing it says so.
        if !waitsForRoom(request) || neverSent != nil { publish(request) }
        return request
    }

    /// Stops waiting for a request, which may have reached the server.
    func abandon(_ request: PendingRequest) {
        var refusal: GrainWireError?
        if case .failure(let error as GrainWireError) = request.refusal?.result { refusal = error }
        finish(request, .failure(GrainWireError.outcomeUnknown(commandID: request.cmd, refusal: refusal)))
    }

    func finish(_ request: PendingRequest, _ result: Result<ReplyMessage, any Error>) {
        guard pending.removeValue(forKey: request.cmd) != nil else { return }
        if request.kind == .command { pendingCommands -= 1 }
        request.done(result)
    }

    /// Sends a command without waiting for a reply.
    func send(in room: RoomState, path: String, body: JSONBody) throws {
        if let error = neverSent { throw error }

        // The gateway would refuse it, and nobody would hear of that: there is no reply to a command sent this way.
        if !room.takesCommands { throw GrainWireError.notConnected }
        var body = body
        body.put("cmd", newID())
        body.put("noreply", true)
        if !publish("rooms/\(room.key)/\(path)", body.data, .command, patience: nil) { throw Self.queueIsFull }
    }

    /// Hands a message to the connection. Returns false when too many wait there already. The client's own messages, a join say,
    /// have as many places again, so that the app cannot take all of them. The connection leaves the message out when its turn
    /// comes only after its patience.
    private func publish(_ topic: String, _ payload: Data, _ kind: PendingRequest.Kind, patience: Duration?) -> Bool {
        let limit = kind == .command ? Self.maxUnsent : 2 * Self.maxUnsent
        return connection?.1.publish(topic, payload, qos: settings.commandQoS, limit: limit, patience: patience) ?? true
    }

    private static let queueIsFull = GrainWireError.notSent(
        "\(maxUnsent) messages are waiting for the connection already. This one was not sent.")

    /// The requests that wait for a reply, oldest first.
    var pendingInOrder: [PendingRequest] {
        pending.values.sorted { $0.order < $1.order }
    }

    /// Sends the commands that wait for a reply and were not sent on this connection yet, under their original command ids: all
    /// of them, or only those of one room. Commands of a room that is not joined at the moment stay back (see `waitsForRoom`).
    func sendWaitingCommands(of room: String? = nil) {
        guard isConnected else { return }
        for request in pendingInOrder where request.kind == .command && request.sentOn != connection?.id {
            if room == nil || request.room == room, !waits(request) { publish(request) }
        }
    }

    /// True for a command whose room is not joined on the server just now, as far as the client knows. Sending it would only
    /// bring back "not-joined"; it is sent once the room is back (see `joined`). A command of a room that has closed has no room
    /// to wait for and is sent, so that its own reply can still arrive.
    func waitsForRoom(_ request: PendingRequest) -> Bool {
        request.kind == .command && rooms[request.room]?.takesCommands == false
    }

    /// True for a request that is not sent again for now, however long ago it was sent last.
    private func waits(_ request: PendingRequest) -> Bool { request.isHeld || waitsForRoom(request) }

    func publish(_ request: PendingRequest) {
        guard isConnected else { return }  // it stays pending and is sent after the reconnect
        let now = now

        // Timers can be late, so this is checked here too. The server remembers a command id for 10 minutes only: a command that
        // is sent again long after its time was up could run twice.
        if now >= request.deadline { return abandon(request) }
        request.lastSentAt = now
        var error = neverSent
        if error == nil {
            wake(by: request.lastSentAt + settings.retryInterval)
            if publish(request.topic, request.payload, request.kind, patience: .milliseconds(request.deadline - now)) {
                request.mayHaveArrived = true
                request.copies += 1
                request.awaited += 1
                request.sentOn = connection?.id
                return
            }
            // There may be room when it is tried again. The app's own request does not wait for that.
            if request.kind == .command { error = Self.queueIsFull }
        }

        // Nothing was sent. When no earlier attempt can have reached the server, the outcome is known: tell the caller now,
        // instead of sending in vain until the request times out. A request that may have arrived earlier still waits for its
        // reply or its deadline.
        if let error, !request.mayHaveArrived { finish(request, .failure(error)) }
    }

    /// The error for a message this connection will never take: the server said in its CONNACK that it takes no message at the
    /// QoS of `commandQoS`. Publishing it all the same would only make the server close the connection.
    private var neverSent: GrainWireError? {
        let qos = settings.commandQoS
        return qos <= serverMaxQoS
            ? nil
            : .notSent(
                "The server does not take messages at MQTT QoS \(qos), which commandQoS asks for. The request was not sent.")
    }

    // MARK: - Messages

    func receive(_ payload: Data, on id: Int) {
        guard connection?.id == id else { return }
        guard let (key, message) = InboxMessage.read(payload) else { return }
        if case .reply(let reply) = message { return receive(reply) }
        if let room = rooms[key] { receive(message, in: room) }
    }

    private func receive(_ reply: ReplyMessage) {
        guard let cmd = reply.cmd, let request = pending[cmd] else { return }
        if reply.status == .ok { return finish(request, .success(reply)) }

        // A reply does not say which copy it answers, so what counts is how many copies are left that may have run.
        request.awaited = max(0, request.awaited - 1)
        request.giveUpAt = nil
        let isCommandError = reply.status == .error && request.kind == .command
        // The room could not be reached. This copy may have run or may run yet, so the request is sent again.
        if isCommandError, reply.code == "unavailable" { return sendAgainLater(request) }
        request.copies -= 1

        // This gateway does not know the connection is in the room (it reconnected elsewhere): join again, then send it again.
        // If the join fails for now, the room tries again later and sends its commands once it is back.
        if isCommandError, reply.code == "not-joined", let room = rooms[request.room] {
            request.sentOn = nil
            finishIfRefused(request)
            return notJoined(room)
        }

        // Nothing was done with this copy. An earlier one may have arrived, so this is no answer to the request: it is sent
        // again, unless another copy was refused.
        if reply.isPassingLimit, request.copies > 0 || request.refusal != nil {
            finishIfRefused(request)
            return sendAgainLater(request)
        }

        // Another copy may be running still, a save that takes longer than the retry interval say, and only a command that
        // succeeded is remembered: the refusal of one copy says nothing of the others.
        guard let refused = request.refused else { return finish(request, .success(reply)) }
        request.refusal = reply
        refused(reply)
        finishIfRefused(request)
    }

    /// Sets the timer, which leaves out what is held (see `PendingRequest`): this may be so no longer.
    private func sendAgainLater(_ request: PendingRequest) {
        wake(by: request.lastSentAt + settings.retryInterval)
    }

    /// Ends a command once every copy of it has been refused: only then is it certain that nothing changed. One that only waits
    /// for copies of earlier connections is given up soon.
    private func finishIfRefused(_ request: PendingRequest) {
        guard let refusal = request.refusal else { return }
        if request.copies <= 0 {
            finish(request, .success(refusal))
        } else if request.awaited == 0 {
            let moment = now + Self.lateReplyWait
            request.giveUpAt = moment
            wake(by: moment)
        }
    }

    // MARK: - Time

    /// Makes sure the client looks at what waits at `moment` at the latest. The moment is rounded up to a tenth of a second, so
    /// that things that wait for nearly the same moment wake the device once.
    func wake(by moment: Int) {
        if state == .paused || (state == .disconnected && starting == nil) { return }
        let moment = (moment + 99) / 100 * 100
        let now = now
        if wakeTimer != nil {
            // Timers stand still while the device sleeps: one that is overdue says so when it fires, which may be long after the
            // app is back. This notices it as soon as the app does something.
            let isOverdue = now - wakeAt > Self.suspended
            if isOverdue { return setWakeTimer(after: 0) }
            if wakeAt <= moment { return }
        }

        wakeAt = moment
        setWakeTimer(after: max(0, moment - now))
    }

    private func setWakeTimer(after wait: Int) {
        wakeTimer?.cancel()
        wakeTimer = post(after: wait) { core in
            core.wakeTimer = nil
            core.wake()
        }
    }

    func stopWakeTimer() {
        wakeTimer?.cancel()
        wakeTimer = nil
    }

    private func wake() {
        // A timer can fire a moment early by this clock.
        let now = max(now, wakeAt)
        if now - wakeAt > Self.suspended { resume() }
        tick(now)
        if let next = nextDeadline { wake(by: max(next, now + 1)) }
    }

    /// Ends the requests whose time is up.
    func expire(_ now: Int) {
        for request in pendingInOrder where now >= request.endsAt { abandon(request) }
    }

    private func tick(_ now: Int) {
        expire(now)
        for request in pendingInOrder {
            if isConnected, now >= request.lastSentAt + settings.retryInterval, !waits(request) { publish(request) }
        }

        for room in Array(rooms.values) { tick(room, now) }
    }

    private var nextDeadline: Int? {
        var next: Int?
        func consider(_ moment: Int?) {
            if let moment { next = min(moment, next ?? moment) }
        }

        for request in pending.values {
            consider(request.endsAt)
            if isConnected, !waits(request) { consider(request.lastSentAt + settings.retryInterval) }
        }
        for room in rooms.values { consider(nextDeadline(of: room)) }
        return next
    }

    /// A delay with up to 25% more or less, so that many clients do not all return at once.
    func spread(_ delay: Int) -> Int {
        Int((Double(delay) * (0.75 + jitter() * 0.5)).rounded())
    }
}

/// A request that waits for its reply. It belongs to the lane.
final class PendingRequest {
    /// A `leave` is over once the room is joined anew.
    enum Kind { case join, sync, leave, command }

    let cmd: String
    /// Later requests have higher numbers.
    let order: Int
    let kind: Kind
    /// The key of the room it is for.
    let room: String
    let topic: String
    let payload: Data
    let deadline: Int
    var lastSentAt: Int
    /// For a command, which can change the room: called with every refusal, at once, also while another copy may still run. Nil
    /// for a request whose first refusal is its answer.
    let refused: ((ReplyMessage) -> Void)?
    /// Called once: with the reply, whatever its status, or with why there is none.
    let done: (Result<ReplyMessage, any Error>) -> Void

    /// True once the request was handed to a connection: the server may have it, whatever happened to that connection.
    var mayHaveArrived = false

    /// The number of the connection the request was last sent on. Nil when it was not sent, or when the gateway said that it did
    /// nothing with it: it is then to be sent as soon as its room is joined.
    var sentOn: Int?

    /// How many copies were handed to a connection and may have run, or may run yet: all but those the server said it changed
    /// nothing with.
    var copies = 0

    /// How many copies may still be answered: those sent on the current connection that have no reply yet.
    var awaited = 0

    /// The last refusal of a copy of a command, while another copy may have run.
    var refusal: ReplyMessage?

    /// When a command is given up before its time is up, because only copies of earlier connections have no reply yet.
    var giveUpAt: Int?

    /// When the request is given up if no reply comes before.
    var endsAt: Int { min(giveUpAt ?? deadline, deadline) }

    /// True for a command that is not sent again for now: one copy was refused, and the reply to another, which may still run, is
    /// on its way. One more copy would only put off the moment at which all of them are answered.
    var isHeld: Bool { refusal != nil && (awaited > 0 || giveUpAt != nil) }

    init(
        cmd: String, order: Int, kind: Kind, room: String, topic: String, payload: Data, deadline: Int, lastSentAt: Int,
        refused: ((ReplyMessage) -> Void)?, done: @escaping (Result<ReplyMessage, any Error>) -> Void
    ) {
        self.cmd = cmd
        self.order = order
        self.kind = kind
        self.room = room
        self.topic = topic
        self.payload = payload
        self.deadline = deadline
        self.lastSentAt = lastSentAt
        self.refused = refused
        self.done = done
    }
}
