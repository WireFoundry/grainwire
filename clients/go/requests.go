package grainwire

import "time"

const (
	// How many commands may wait for a reply at the same time, and how many pages of a room's history.
	maxPending = 1000
	// How long a leave waits for its reply.
	leaveTimeout = 5 * time.Second

	// How long a command of which one copy was refused waits for the reply to a copy that was sent on an earlier connection. A
	// gateway passes such a reply on to the connection after it, but only when it still can.
	lateReplyWait = 3 * time.Second
)

// requestKind says what a request is for.
type requestKind int

const (
	joinRequest requestKind = iota
	syncRequest
	leaveRequest
	commandRequest
)

// isPassingLimit is true for a refusal because of a limit that passes. The gateway did nothing with the request.
func isPassingLimit(reply *replyMessage) bool {
	return reply.status == "rejected" && (reply.code == "rate-limited" || reply.code == "too-many-requests")
}

// outcome is how a request ended: with the reply, whatever its status, or with why there is none.
type outcome struct {
	reply *replyMessage
	err   error
}

// pendingRequest is a request that waits for its reply.
type pendingRequest struct {
	cmd string
	// Counts the requests of the client, so the oldest has the lowest.
	number int
	kind   requestKind
	// The key of the room it is for.
	room       string
	topic      string
	payload    []byte
	deadline   time.Duration
	lastSentAt time.Duration
	// Called once.
	done func(outcome)
	// For a command, which can change the room: called with every refusal, at once, also while another copy may still run. Nil
	// for a request whose first refusal is its answer.
	refused func(*replyMessage)

	// How many copies were handed to a connection and may have run, or may run yet: all but those the server said it changed
	// nothing with.
	copies int
	// How many copies may still be answered: those sent on the current connection that have no reply yet.
	awaited int
	// The last refusal of a copy of a command, while another copy may have run.
	refusal *replyMessage
	// When a command is given up before its time is up, because only copies of earlier connections have no reply yet. It is 0
	// when it is not.
	giveUpAt time.Duration

	// True once the request was handed to a connection: the server may have it, whatever happened to that connection.
	mayHaveArrived bool
	// The number of the connection the request was last sent on. It is 0 when it was not sent, or when the gateway said that
	// it did nothing with it: it is then to be sent as soon as its room is joined.
	sentOn int
}

// isHeld is true for a command that is not sent again for now: one copy was refused, and the reply to another, which may still
// run, is on its way. One more copy would only put off the moment at which all of them are answered.
func (r *pendingRequest) isHeld() bool {
	return r.refusal != nil && (r.awaited > 0 || r.giveUpAt > 0)
}

// endsAt is when the request is given up if no reply comes before.
func (r *pendingRequest) endsAt() time.Duration {
	if r.giveUpAt > 0 {
		return min(r.giveUpAt, r.deadline)
	}
	return r.deadline
}
