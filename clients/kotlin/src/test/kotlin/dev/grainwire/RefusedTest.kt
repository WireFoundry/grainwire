package dev.grainwire

import dev.grainwire.support.Outcome
import dev.grainwire.support.Published
import dev.grainwire.support.ScriptedGateway
import dev.grainwire.support.changed
import dev.grainwire.support.json
import dev.grainwire.support.joinedReply
import dev.grainwire.support.ok
import dev.grainwire.support.resynced
import dev.grainwire.support.scripted
import dev.grainwire.support.snapshot
import dev.grainwire.support.unavailable
import dev.grainwire.support.watch
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertFalse
import org.junit.jupiter.api.Assertions.assertNotEquals
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Assertions.assertTrue
import org.junit.jupiter.api.Assertions.fail
import org.junit.jupiter.api.Test
import org.junit.jupiter.params.ParameterizedTest
import org.junit.jupiter.params.provider.CsvSource
import org.junit.jupiter.params.provider.FieldSource
import org.junit.jupiter.params.provider.ValueSource
import kotlin.time.Duration.Companion.seconds

/**
 * What a refusal means for a command that was sent more than once, for a room that was created again, and for a limit that
 * passes, against a gateway the test scripts.
 */
class RefusedTest {
    /** The server's refusal with this code. */
    private fun refusal(code: String) = json("status" to if (code in REJECTIONS) "rejected" else "error", "code" to code)

    private fun codeOf(error: Throwable?): String = when (error) {
        is RejectedException -> error.code
        is RoomException -> error.code
        else -> fail("not a refusal: $error")
    }

    /** The code of the refusal the app was told, which says that nothing changed. */
    private fun refusedWith(call: Outcome<*>) = codeOf(call.error)

    /** The code of the refusal beside the unknown outcome the app was told. */
    private fun unknownAfter(call: Outcome<*>, command: Published): String {
        val error = call.failedWith<OutcomeUnknownException>()
        assertEquals(command.cmd, error.commandId)
        return codeOf(error.cause)
    }

    /** Joins the room again on a new connection, with nothing changed in it. */
    private fun ScriptedGateway.joinedAgain() {
        reconnected()
        val rejoin = untilSent("sys/join", 2)
        deliver(snapshot())
        reply(rejoin, joinedReply)
    }

    // ---------------------------------------------------------------- a command of which a copy is refused

    @ParameterizedTest
    @FieldSource("REFUSALS")
    fun `C44 a command that was sent once and is refused changed nothing`(code: String) = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        reply(untilSent("cmd/add", 1), refusal(code))
        assertEquals(code, refusedWith(adding))
    }

    @ParameterizedTest
    @FieldSource("REFUSALS")
    fun `C44 a command succeeds when one copy is refused and the other runs`(code: String) = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }

        // The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
        val second = untilSent("cmd/add", 2)
        pass(1000)
        reply(second, refusal(code))
        assertTrue(adding.isPending)

        // The app hears at once of a room that is gone, and the command still gets its own reply.
        assertEquals(code in setOf("room-not-found", "stale-room", "not-member"), room.isClosed)
        pass(5000)
        assertEquals(2, sent("cmd/add").size)
        reply(second, ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @ParameterizedTest
    @FieldSource("REFUSALS")
    fun `C44 a command of which every copy is refused changed nothing`(code: String) = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        val second = untilSent("cmd/add", 2)
        reply(second, refusal("handler-error"))
        assertTrue(adding.isPending)
        reply(second, refusal(code))
        assertEquals(code, refusedWith(adding))
    }

    @ParameterizedTest
    @FieldSource("REFUSALS")
    fun `C44 a command has an unknown outcome when one copy is refused and the other gets no reply`(code: String) =
        scripted {
            val room = join(connected { requestTimeout = 10.seconds })
            val adding = start { room.request("add") }
            val second = untilSent("cmd/add", 2)
            reply(second, refusal(code))
            pass(6800)
            assertTrue(adding.isPending)
            pass(300)
            assertEquals(code, unknownAfter(adding, second))
        }

    @ParameterizedTest
    @FieldSource("REFUSALS")
    fun `C44 a command has an unknown outcome soon when only a copy of the connection before has no reply`(code: String) =
        scripted {
            val room = join(connected())
            val adding = start { room.request("add") }
            untilSent("cmd/add", 1)
            joinedAgain()
            val second = untilSent("cmd/add", 2)
            reply(second, refusal(code))
            pass(2900)
            assertTrue(adding.isPending, "the gateway can pass on a reply to the first copy")
            pass(200)
            assertEquals(code, unknownAfter(adding, second))
        }

    @ParameterizedTest
    @ValueSource(booleans = [true, false])
    fun `C44 a reply that the gateway passes on from the connection before is not taken for the last one`(runs: Boolean) =
        scripted {
            val room = join(connected())
            val adding = start { room.request("add") }
            val first = untilSent("cmd/add", 1)
            joinedAgain()
            val second = untilSent("cmd/add", 2)
            reply(first, refusal("not-committed"))
            pass(2000)
            assertTrue(adding.isPending)
            reply(second, if (runs) ok(5) else refusal("nope"))
            if (runs) assertEquals(JsonPrimitive(5), adding.value) else assertEquals("nope", refusedWith(adding))
        }

    @Test
    fun `C44 a reply passed on before the command is sent again does not count for the copies after it`() = scripted {
        val room = join(connected { requestTimeout = 20.seconds })
        val adding = start { room.request("add") }
        val first = untilSent("cmd/add", 1)
        reconnected()
        reply(first, unavailable)
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        val third = untilSent("cmd/add", 3)
        reply(third, refusal("not-committed"))
        pass(5000)
        assertTrue(adding.isPending, "one of the two copies on this connection has no reply yet")
        reply(third, ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @ParameterizedTest
    @CsvSource(
        "not-committed, not-joined", "not-joined, not-committed",
        "not-committed, rate-limited", "rate-limited, not-committed",
        "not-committed, too-many-requests", "too-many-requests, not-committed",
    )
    fun `C44 a command has the same outcome whichever of a refusal and a limit comes first`(first: String, last: String) =
        scripted {
            val room = join(connected())
            val adding = start { room.request("add") }
            untilSent("cmd/add", 1)
            joinedAgain()
            val third = untilSent("cmd/add", 3)
            reply(third, refusal(first))
            reply(third, refusal(last))
            pass(2900)
            assertTrue(adding.isPending)
            pass(200)
            assertEquals("not-committed", unknownAfter(adding, third))
            assertEquals(3, sent("cmd/add").size)
        }

    @Test
    fun `a command is sent again on the next connection after one of its copies was refused`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        val second = untilSent("cmd/add", 2)
        reply(second, refusal("not-committed"))
        joinedAgain()
        val third = untilSent("cmd/add", 3)
        assertEquals(second.cmd, third.cmd)
        reply(third, ok(5))
        assertEquals(JsonPrimitive(5), adding.value)
    }

    @Test
    fun `a command is sent again when one copy is refused and the room cannot be reached for the other`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        val second = untilSent("cmd/add", 2)
        reply(second, refusal("not-committed"))
        pass(4000)
        reply(second, unavailable)
        val third = untilSent("cmd/add", 3)
        assertTrue(third.at - second.at <= 4200, "it is sent again soon")

        // The copy for which the room could not be reached may have run.
        reply(third, refusal("nope"))
        pass(3100)
        assertEquals("nope", unknownAfter(adding, second))
    }

    @ParameterizedTest
    @ValueSource(strings = ["not-joined", "rate-limited", "too-many-requests"])
    fun `C44 a command changed nothing when one copy is refused and the gateway did nothing with the other`(code: String) =
        scripted {
            val room = join(connected())
            val adding = start { room.request("add") }
            val second = untilSent("cmd/add", 2)
            reply(second, refusal("not-committed"))
            reply(second, refusal(code))
            assertEquals("not-committed", refusedWith(adding))
            assertFalse(room.isClosed)
            assertEquals(if (code == "not-joined") 2 else 1, sent("sys/join").size)
        }

    @Test
    fun `a command of a room that closed while the client was away has an unknown outcome`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        untilSent("cmd/add", 1)
        reconnected()
        reply(untilSent("sys/join", 2), refusal("room-not-found"))
        val second = untilSent("cmd/add", 2)
        reply(second, refusal("not-joined"))
        pass(3100)
        assertEquals("not-joined", unknownAfter(adding, second))
        assertEquals(ClosedReason.LOST, room.closedReason)
    }

    @Test
    fun `a copy the gateway did nothing with leaves no doubt`() = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        reply(untilSent("cmd/add", 1), refusal("not-joined"))
        deliver(snapshot())
        reply(untilSent("sys/join", 2), joinedReply)
        reply(untilSent("cmd/add", 2), refusal("not-member"))
        assertEquals("not-member", refusedWith(adding))
    }

    @Test
    fun `a command of which a copy was refused has an unknown outcome when the client is closed`() = scripted {
        val client = connected()
        val room = join(client)
        val adding = start { room.request("add") }
        val second = untilSent("cmd/add", 2)
        reply(second, refusal("nope"))
        client.close()
        settle()
        assertEquals("nope", unknownAfter(adding, second))
    }

    @Test
    fun `a page of history that is refused says why, however often it was asked for`() = scripted {
        val room = join(connected())
        val reading = start { room.history() }
        reply(untilSent("sys/history", 2), refusal("not-member"))
        assertEquals("not-member", refusedWith(reading))
        assertEquals(ClosedReason.REMOVED, room.closedReason)
    }

    // ---------------------------------------------------------------- a room that was created again

    @ParameterizedTest
    @CsvSource("false, false", "false, true", "true, false", "true, true")
    fun `C45 a stale command does not end the room that was created in place of its own`(
        mayHaveRun: Boolean,
        snapshotIsLost: Boolean,
    ) = scripted {
        val room = join(connected())
        val seen = room.watch()
        var adding = start { room.request("add") }
        val first = untilSent("cmd/add", 1)
        if (mayHaveRun) reconnected() else reply(first, refusal("not-joined"))
        val rejoin = untilSent("sys/join", 2)
        if (!snapshotIsLost) deliver(CREATED_AGAIN)
        reply(rejoin, JsonObject(joinedReply + IN_NEW_ROOM))
        val second = untilSent("cmd/add", 2)
        assertEquals(JsonPrimitive("i1"), second.body["ri"])
        reply(second, refusal("stale-room"))
        val stale = adding
        assertEquals(mayHaveRun, stale.isPending)
        assertFalse(room.isClosed)

        if (snapshotIsLost) {
            // A command the app makes now is meant for what it sees, the old room. It changes nothing and ends nothing.
            adding = start { room.request("add") }
            val third = untilSent("cmd/add", 3)
            assertEquals(JsonPrimitive("i1"), third.body["ri"])
            reply(third, refusal("stale-room"))
            assertEquals("stale-room", refusedWith(adding))
            assertFalse(room.isClosed)

            // The room asks for the snapshot soon, and again when that one is lost too.
            val firstSync = untilSent("sys/sync", 1)
            assertTrue(firstSync.at - second.at <= 400, "it asks soon")
            reply(firstSync, JsonObject(resynced + IN_NEW_ROOM))
            val secondSync = untilSent("sys/sync", 2)
            assertTrue(secondSync.at - firstSync.at <= 2200, "it asks again")
            deliver(CREATED_AGAIN)
            reply(secondSync, JsonObject(resynced + IN_NEW_ROOM))
        }

        deliver(changed(1, 101, ri = "i2"))
        assertEquals(listOf("S0", "S100", "E101#1"), seen)

        // The new room takes commands, and one that finds it gone ends it.
        val commands = sent("cmd/add").size
        adding = start { room.request("add") }
        val command = untilSent("cmd/add", commands + 1)
        assertEquals(JsonPrimitive("i2"), command.body["ri"])
        reply(command, ok(102))
        assertEquals(JsonPrimitive(102), adding.value)
        adding = start { room.request("add") }
        reply(untilSent("cmd/add", commands + 2), refusal("stale-room"))
        assertEquals("stale-room", refusedWith(adding))
        assertEquals(ClosedReason.LOST, room.closedReason)
        pass(3100)
        assertEquals("stale-room", if (mayHaveRun) unknownAfter(stale, second) else refusedWith(stale))
    }

    @Test
    fun `C45 a sync whose snapshot is lost tells that the room was created again`() = scripted {
        val room = join(connected())
        val seen = room.watch()
        val syncing = start { room.sync() }
        val sync = untilSent("sys/sync", 1)
        reply(sync, JsonObject(resynced + IN_NEW_ROOM))
        syncing.value
        val adding = start { room.request("add") }
        reply(untilSent("cmd/add", 1), refusal("stale-room"))
        assertEquals("stale-room", refusedWith(adding))
        assertFalse(room.isClosed)
        val again = untilSent("sys/sync", 2)
        assertTrue(again.at - sync.at <= 400, "it asks soon")
        deliver(CREATED_AGAIN)
        reply(again, JsonObject(resynced + IN_NEW_ROOM))
        assertEquals(listOf("S0", "S100"), seen)
    }

    // ---------------------------------------------------------------- a limit of the gateway

    @ParameterizedTest
    @ValueSource(strings = ["rate-limited", "too-many-requests"])
    fun `C46 a command that may have run is sent again after a limit was hit`(code: String) = scripted {
        val room = join(connected())
        var adding = start { room.request("add") }
        val second = untilSent("cmd/add", 2)
        reply(second, refusal(code))
        val third = untilSent("cmd/add", 3)
        assertEquals(second.cmd, third.cmd)
        assertTrue(third.at - second.at in 3000..3100, "after the retry interval")
        reply(third, ok(5))
        assertEquals(JsonPrimitive(5), adding.value)

        // While the limit lasts, its time runs out like that of any other.
        adding = start { room.request("add") }
        for (copy in 5..8) reply(untilSent("cmd/add", copy), refusal(code))
        pass(4000)
        assertNull(adding.failedWith<OutcomeUnknownException>().cause)
    }

    @ParameterizedTest
    @ValueSource(strings = ["rate-limited", "too-many-requests"])
    fun `C46 a command that was sent once fails at once when a limit was hit`(code: String) = scripted {
        val room = join(connected())
        val adding = start { room.request("add") }
        reply(untilSent("cmd/add", 1), refusal(code))
        assertEquals(code, refusedWith(adding))
    }

    @ParameterizedTest
    @ValueSource(strings = ["rate-limited", "too-many-requests"])
    fun `C46 a join that may have been accepted is sent again after a limit was hit`(code: String) = scripted {
        val client = connected()
        val joining = start { client.join("counter", "r1") }
        reply(untilSent("sys/join", 2), refusal(code))
        assertTrue(joining.isPending)
        val third = untilSent("sys/join", 3)
        deliver(snapshot())
        reply(third, joinedReply)
        assertFalse(joining.value.isClosed)
    }

    @ParameterizedTest
    @ValueSource(strings = ["rate-limited", "too-many-requests"])
    fun `C46 a room is joined again later when its rejoin hits a limit`(code: String) = scripted {
        val room = join(connected(), snapshot(h = 4))
        reconnected()
        val second = untilSent("sys/join", 2)
        reply(second, refusal(code))
        assertFalse(room.isClosed)
        val third = untilSent("sys/join", 3)
        assertNotEquals(second.cmd, third.cmd)
        assertEquals(json("create" to false, "ri" to "i1", "h" to 4, "cmd" to third.cmd), third.body)
        deliver(snapshot(h = 4, after = 4))
        reply(third, joinedReply)
        got { room.send("add") }
    }

    private companion object {
        val REJECTIONS = setOf("nope", "forbidden", "rate-limited", "too-many-requests")

        /** The server refuses with the first six before it looks whether it knows the command id, and with the others after it. */
        @JvmField
        val REFUSALS = listOf(
            "room-not-found", "stale-room", "not-member", "forbidden", "unknown-command", "unknown-room-type",
            "nope", "handler-error", "not-committed",
        )

        val CREATED_AGAIN = snapshot(value = 100, ri = "i2")
        val IN_NEW_ROOM = json("ri" to "i2", "se" to "e1", "at" to 0)
    }
}
