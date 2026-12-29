import Testing

@testable import GrainWire

/// What a refusal means for a command that was sent more than once, for a room that was created again, and for a limit that
/// passes, against a gateway the test scripts.
struct RefusedTests {
    /// The server refuses with the first six before it looks whether it knows the command id, and with the others after it.
    private static let refusals = [
        "room-not-found", "stale-room", "not-member", "forbidden", "unknown-command", "unknown-room-type",
        "nope", "handler-error", "not-committed",
    ]
    private static let limits = ["rate-limited", "too-many-requests"]

    private static let createdAgain = snapshot(value: 100, ri: "i2")
    private static let inNewRoom: JSON = ["ri": "i2", "se": "e1", "at": 0]

    private func isRejection(_ code: String) -> Bool { (["nope", "forbidden"] + Self.limits).contains(code) }

    /// The server's refusal with this code.
    private func refusal(_ code: String) -> JSON {
        ["status": isRejection(code) ? "rejected" : "error", "code": .string(code)]
    }

    /// What the app is told when a call changed nothing.
    private func refused(_ code: String) -> GrainWireError {
        isRejection(code) ? .rejected(code: code, reason: nil) : .failed(code: code, reason: nil)
    }

    /// What the app is told when one copy of a command was refused and another may have run.
    private func unknown(_ command: Published, after code: String) -> GrainWireError {
        .outcomeUnknown(commandID: command.cmd, refusal: refused(code))
    }

    /// Joins the room again on a new connection, with nothing changed in it.
    private func joinedAgain(_ gateway: ScriptedGateway) throws {
        gateway.reconnected()
        let rejoin = try gateway.untilSent("sys/join", 2)
        gateway.deliver(snapshot())
        gateway.reply(rejoin, joinedReply)
    }

    // MARK: - A command of which a copy is refused

    @Test(arguments: refusals)
    func `C44 a command that was sent once and is refused changed nothing`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            gateway.reply(try gateway.untilSent("cmd/add", 1), refusal(code))
            #expect(adding.failure == refused(code))
        }
    }

    @Test(arguments: refusals)
    func `C44 a command succeeds when one copy is refused and the other runs`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }

            // The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.pass(1000)
            gateway.reply(second, refusal(code))
            #expect(adding.isPending)

            // The app hears at once of a room that is gone, and the command still gets its own reply.
            #expect(room.isClosed == ["room-not-found", "stale-room", "not-member"].contains(code))
            gateway.pass(5000)
            #expect(gateway.sent("cmd/add").count == 2)
            gateway.reply(second, ok(5))
            #expect(try JSON(adding.value) == 5)
        }
    }

    @Test(arguments: refusals)
    func `C44 a command of which every copy is refused changed nothing`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("handler-error"))
            #expect(adding.isPending)
            gateway.reply(second, refusal(code))
            #expect(adding.failure == refused(code))
        }
    }

    @Test(arguments: refusals)
    func `C44 a command has an unknown outcome when one copy is refused and the other gets no reply`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected { $0.requestTimeout = .seconds(10) })
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal(code))
            gateway.pass(6800)
            #expect(adding.isPending)
            gateway.pass(300)
            #expect(adding.failure == unknown(second, after: code))
        }
    }

    @Test(arguments: refusals)
    func `C44 a command has an unknown outcome soon when only a copy of the connection before has no reply`(
        code: String
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            _ = try gateway.untilSent("cmd/add", 1)
            try joinedAgain(gateway)
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal(code))
            gateway.pass(2900)
            #expect(adding.isPending, "the gateway can pass on a reply to the first copy")
            gateway.pass(200)
            #expect(adding.failure == unknown(second, after: code))
        }
    }

    @Test(arguments: [true, false])
    func `C44 a reply that the gateway passes on from the connection before is not taken for the last one`(
        runs: Bool
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            let first = try gateway.untilSent("cmd/add", 1)
            try joinedAgain(gateway)
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(first, refusal("not-committed"))
            gateway.pass(2000)
            #expect(adding.isPending)
            gateway.reply(second, runs ? ok(5) : refusal("nope"))
            if runs {
                #expect(try JSON(adding.value) == 5)
            } else {
                #expect(adding.failure == refused("nope"))
            }
        }
    }

    @Test
    func `C44 a reply passed on before the command is sent again does not count for the copies after it`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected { $0.requestTimeout = .seconds(20) })
            let adding = gateway.start { try await room.request("add", json: nil) }
            let first = try gateway.untilSent("cmd/add", 1)
            gateway.reconnected()
            gateway.reply(first, unavailable)
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            let third = try gateway.untilSent("cmd/add", 3)
            gateway.reply(third, refusal("not-committed"))
            gateway.pass(5000)
            #expect(adding.isPending, "one of the two copies on this connection has no reply yet")
            gateway.reply(third, ok(5))
            #expect(try JSON(adding.value) == 5)
        }
    }

    @Test(arguments: ["not-joined"] + limits, [true, false])
    func `C44 a command has the same outcome whichever of a refusal and a limit comes first`(
        code: String, isRefusedFirst: Bool
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            _ = try gateway.untilSent("cmd/add", 1)
            try joinedAgain(gateway)
            let third = try gateway.untilSent("cmd/add", 3)
            for answer in isRefusedFirst ? ["not-committed", code] : [code, "not-committed"] {
                gateway.reply(third, refusal(answer))
            }
            gateway.pass(2900)
            #expect(adding.isPending)
            gateway.pass(200)
            #expect(adding.failure == unknown(third, after: "not-committed"))
            #expect(gateway.sent("cmd/add").count == 3)
        }
    }

    @Test
    func `a command is sent again on the next connection after one of its copies was refused`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("not-committed"))
            try joinedAgain(gateway)
            let third = try gateway.untilSent("cmd/add", 3)
            #expect(third.cmd == second.cmd)
            gateway.reply(third, ok(5))
            #expect(try JSON(adding.value) == 5)
        }
    }

    @Test
    func `a command is sent again when one copy is refused and the room cannot be reached for the other`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("not-committed"))
            gateway.pass(4000)
            gateway.reply(second, unavailable)
            let third = try gateway.untilSent("cmd/add", 3)
            #expect(third.at - second.at <= 4200, "it is sent again soon")

            // The copy for which the room could not be reached may have run.
            gateway.reply(third, refusal("nope"))
            gateway.pass(3100)
            #expect(adding.failure == unknown(second, after: "nope"))
        }
    }

    @Test(arguments: ["not-joined"] + limits)
    func `C44 a command changed nothing when one copy is refused and the gateway did nothing with the other`(
        code: String
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("not-committed"))
            gateway.reply(second, refusal(code))
            #expect(adding.failure == refused("not-committed"))
            #expect(!room.isClosed)
            #expect(gateway.sent("sys/join").count == (code == "not-joined" ? 2 : 1))
        }
    }

    @Test
    func `a command of a room that closed while the client was away has an unknown outcome`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            _ = try gateway.untilSent("cmd/add", 1)
            gateway.reconnected()
            gateway.reply(try gateway.untilSent("sys/join", 2), refusal("room-not-found"))
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("not-joined"))
            gateway.pass(3100)
            #expect(adding.failure == unknown(second, after: "not-joined"))
            #expect(room.closedReason == .lost)
        }
    }

    @Test
    func `a copy the gateway did nothing with leaves no doubt`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            gateway.reply(try gateway.untilSent("cmd/add", 1), refusal("not-joined"))
            gateway.deliver(snapshot())
            gateway.reply(try gateway.untilSent("sys/join", 2), joinedReply)
            gateway.reply(try gateway.untilSent("cmd/add", 2), refusal("not-member"))
            #expect(adding.failure == refused("not-member"))
        }
    }

    @Test
    func `a command of which a copy was refused has an unknown outcome when the client is closed`() throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let room = try gateway.join(client)
            let adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal("nope"))
            client.close()
            gateway.settle()
            #expect(adding.failure == unknown(second, after: "nope"))
        }
    }

    @Test
    func `a page of history that is refused says why, however often it was asked for`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let reading = gateway.start { try await room.history() }
            gateway.reply(try gateway.untilSent("sys/history", 2), refusal("not-member"))
            #expect(reading.failure == refused("not-member"))
            #expect(room.closedReason == .removed)
        }
    }

    // MARK: - A room that was created again

    @Test(arguments: [false, true], [false, true])
    func `C45 a stale command does not end the room that was created in place of its own`(
        mayHaveRun: Bool, snapshotIsLost: Bool
    ) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = room.watch()
            let add: @Sendable () async throws -> RawJSON = { try await room.request("add", json: nil) }
            var adding = gateway.start(add)
            let first = try gateway.untilSent("cmd/add", 1)
            if mayHaveRun { gateway.reconnected() } else { gateway.reply(first, refusal("not-joined")) }
            let rejoin = try gateway.untilSent("sys/join", 2)
            if !snapshotIsLost { gateway.deliver(Self.createdAgain) }
            gateway.reply(rejoin, joinedReply + Self.inNewRoom)
            let second = try gateway.untilSent("cmd/add", 2)
            #expect(second.body["ri"] == "i1")
            gateway.reply(second, refusal("stale-room"))
            let stale = adding
            #expect(stale.isPending == mayHaveRun)
            #expect(!room.isClosed)

            if snapshotIsLost {
                // A command the app makes now is meant for what it sees, the old room. It changes nothing and ends nothing.
                adding = gateway.start(add)
                let third = try gateway.untilSent("cmd/add", 3)
                #expect(third.body["ri"] == "i1")
                gateway.reply(third, refusal("stale-room"))
                #expect(adding.failure == refused("stale-room"))
                #expect(!room.isClosed)

                // The room asks for the snapshot soon, and again when that one is lost too.
                let firstSync = try gateway.untilSent("sys/sync", 1)
                #expect(firstSync.at - second.at <= 400, "it asks soon")
                gateway.reply(firstSync, resynced + Self.inNewRoom)
                let secondSync = try gateway.untilSent("sys/sync", 2)
                #expect(secondSync.at - firstSync.at <= 2200, "it asks again")
                gateway.deliver(Self.createdAgain)
                gateway.reply(secondSync, resynced + Self.inNewRoom)
            }

            gateway.deliver(changed(1, 101, ri: "i2"))
            #expect(seen.value == ["S0", "S100", "E101#1"])

            // The new room takes commands, and one that finds it gone ends it.
            let commands = gateway.sent("cmd/add").count
            adding = gateway.start(add)
            let command = try gateway.untilSent("cmd/add", commands + 1)
            #expect(command.body["ri"] == "i2")
            gateway.reply(command, ok(102))
            #expect(try JSON(adding.value) == 102)
            adding = gateway.start(add)
            gateway.reply(try gateway.untilSent("cmd/add", commands + 2), refusal("stale-room"))
            #expect(adding.failure == refused("stale-room"))
            #expect(room.closedReason == .lost)
            gateway.pass(3100)
            #expect(stale.failure == (mayHaveRun ? unknown(second, after: "stale-room") : refused("stale-room")))
        }
    }

    @Test
    func `C45 a sync whose snapshot is lost tells that the room was created again`() throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let seen = room.watch()
            let syncing = gateway.start { try await room.sync() }
            let sync = try gateway.untilSent("sys/sync", 1)
            gateway.reply(sync, resynced + Self.inNewRoom)
            try syncing.value
            let adding = gateway.start { try await room.request("add", json: nil) }
            gateway.reply(try gateway.untilSent("cmd/add", 1), refusal("stale-room"))
            #expect(adding.failure == refused("stale-room"))
            #expect(!room.isClosed)
            let again = try gateway.untilSent("sys/sync", 2)
            #expect(again.at - sync.at <= 400, "it asks soon")
            gateway.deliver(Self.createdAgain)
            gateway.reply(again, resynced + Self.inNewRoom)
            #expect(seen.value == ["S0", "S100"])
        }
    }

    // MARK: - A limit of the gateway

    @Test(arguments: limits)
    func `C46 a command that may have run is sent again after a limit was hit`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            var adding = gateway.start { try await room.request("add", json: nil) }
            let second = try gateway.untilSent("cmd/add", 2)
            gateway.reply(second, refusal(code))
            let third = try gateway.untilSent("cmd/add", 3)
            #expect(third.cmd == second.cmd)
            #expect(3000...3100 ~= third.at - second.at, "after the retry interval")
            gateway.reply(third, ok(5))
            #expect(try JSON(adding.value) == 5)

            // While the limit lasts, its time runs out like that of any other.
            adding = gateway.start { try await room.request("add", json: nil) }
            var last = third
            for copy in 5...8 {
                last = try gateway.untilSent("cmd/add", copy)
                gateway.reply(last, refusal(code))
            }
            gateway.pass(4000)
            #expect(adding.failure == .outcomeUnknown(commandID: last.cmd))
        }
    }

    @Test(arguments: limits)
    func `C46 a command that was sent once fails at once when a limit was hit`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected())
            let adding = gateway.start { try await room.request("add", json: nil) }
            gateway.reply(try gateway.untilSent("cmd/add", 1), refusal(code))
            #expect(adding.failure == refused(code))
        }
    }

    @Test(arguments: limits)
    func `C46 a join that may have been accepted is sent again after a limit was hit`(code: String) throws {
        try scripted { gateway in
            let client = try gateway.connected()
            let joining = gateway.start { try await client.join("counter", id: "r1") }
            gateway.reply(try gateway.untilSent("sys/join", 2), refusal(code))
            #expect(joining.isPending)
            let third = try gateway.untilSent("sys/join", 3)
            gateway.deliver(snapshot())
            gateway.reply(third, joinedReply)
            #expect(try !joining.value.isClosed)
        }
    }

    @Test(arguments: limits)
    func `C46 a room is joined again later when its rejoin hits a limit`(code: String) throws {
        try scripted { gateway in
            let room = try gateway.join(try gateway.connected(), snapshot(h: 4))
            gateway.reconnected()
            let second = try gateway.untilSent("sys/join", 2)
            gateway.reply(second, refusal(code))
            #expect(!room.isClosed)
            let third = try gateway.untilSent("sys/join", 3)
            #expect(third.cmd != second.cmd)
            #expect(third.body == ["create": false, "ri": "i1", "h": 4, "cmd": .string(third.cmd)])
            gateway.deliver(snapshot(h: 4, after: 4))
            gateway.reply(third, joinedReply)
            try gateway.got { try await room.send("add") }
        }
    }
}
