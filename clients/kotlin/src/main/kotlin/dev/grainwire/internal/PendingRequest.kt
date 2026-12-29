package dev.grainwire.internal

import dev.grainwire.GrainWireException
import dev.grainwire.Room
import kotlinx.coroutines.CompletableDeferred
import kotlinx.serialization.json.JsonElement

/** A [LEAVE] is over once the room is joined anew. */
internal enum class RequestKind { JOIN, SYNC, LEAVE, COMMAND }

/**
 * A request that waits for its reply.
 *
 * @property done Called once: with the reply, whatever its status, or with why there is none.
 * @property refused For a command, which can change the room: called with every refusal, at once, also while another copy may
 * still run. Null for a request whose first refusal is its answer.
 */
internal class PendingRequest(
    val cmd: String,
    val kind: RequestKind,
    val roomKey: String,
    val topic: String,
    val payload: ByteArray,
    val deadline: Long,
    var lastSentAt: Long,
    val done: (ReplyMessage?, GrainWireException?) -> Unit,
    val refused: ((ReplyMessage) -> Unit)? = null,
) {
    /** True once the request was handed to a connection: the server may have it, whatever happened to that connection. */
    var mayHaveArrived = false

    /**
     * How many copies were handed to a connection and may have run, or may run yet: all but those the server said it changed
     * nothing with.
     */
    var copies = 0

    /** How many copies may still be answered: those sent on the current connection that have no reply yet. */
    var awaited = 0

    /** The last refusal of a copy of a command, while another copy may have run. */
    var refusal: ReplyMessage? = null

    /** When a command is given up before its time is up, because only copies of earlier connections have no reply yet. */
    var giveUpAt: Long? = null

    /** When the request is given up if no reply comes before. */
    val endsAt: Long get() = minOf(giveUpAt ?: deadline, deadline)

    /**
     * True for a command that is not sent again for now: one copy was refused, and the reply to another, which may still run,
     * is on its way. One more copy would only put off the moment at which all of them are answered.
     */
    val isHeld: Boolean get() = refusal != null && (awaited > 0 || giveUpAt != null)

    /**
     * The connection the request was last sent on. Null when it was not sent, or when the gateway said that it did nothing
     * with it: it is then to be sent as soon as its room is joined.
     */
    var sentOn: TransportConnection? = null
}

/**
 * A join that is not over. Everyone who asks for the same room meanwhile waits for the same outcome. The join is made with
 * all that [starter], the first of them, asked for.
 */
internal class JoinOperation(
    val room: Room,
    val create: Boolean,
    val options: JsonElement?,
    val starter: CompletableDeferred<Room>,
) {
    val waiters = arrayListOf(starter)
    var started = false
    var over = false
}

/** How many commands may wait for a reply at the same time, and how many pages of a room's history. */
internal const val MAX_PENDING = 1000

/**
 * The most messages of the app that wait for a slow connection. The client's own, a join say, have as many places again, so
 * that the app cannot take all of them.
 */
internal const val MAX_UNSENT = 1000

/**
 * How long a command of which one copy was refused waits for the reply to a copy that was sent on an earlier connection, in
 * milliseconds. A gateway passes such a reply on to the connection after it, but only when it still can.
 */
internal const val LATE_REPLY_WAIT = 3_000L
