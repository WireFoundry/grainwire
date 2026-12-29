package grainwire

import (
	"errors"
	"fmt"
	"strings"
	"testing"
	"time"
)

// What a refusal means for a command that was sent more than once, for a room that was created again, and for a limit that
// passes.

// refusalReply is the server's refusal with this code.
func refusalReply(code string) string {
	switch code {
	case "nope", "forbidden", "rate-limited", "too-many-requests":
		return fmt.Sprintf(`"status":"rejected","code":%q`, code)
	default:
		return fmt.Sprintf(`"status":"error","code":%q`, code)
	}
}

// The server refuses with the first six before it looks whether it knows the command id, and with the others after it.
var refusalCodes = []string{
	"room-not-found", "stale-room", "not-member", "forbidden", "unknown-command", "unknown-room-type",
	"nope", "handler-error", "not-committed",
}

var limitCodes = []string{"rate-limited", "too-many-requests"}

// forEach runs a test once for each code, against a gateway of its own.
func forEach(t *testing.T, codes []string, test func(g *scriptedGateway, code string)) {
	for _, code := range codes {
		t.Run(code, func(t *testing.T) {
			scripted(t, func(g *scriptedGateway) { test(g, code) })
		})
	}
}

// codeOf is the code of a refusal, which says that nothing changed.
func codeOf(t testing.TB, err error) string {
	t.Helper()
	if rejected, ok := errors.AsType[*RejectedError](err); ok {
		return rejected.Code
	}
	return failsWith[*RoomError](t, err).Code
}

// refusedWith is the code of the refusal the app was told.
func refusedWith(g *scriptedGateway, call *task[int]) string {
	g.Helper()
	err := call.failed(g)
	if _, isUnknown := errors.AsType[*OutcomeUnknownError](err); isUnknown {
		g.Fatalf("the outcome is unknown: %v", err)
	}
	return codeOf(g, err)
}

// unknownAfter is the code of the refusal beside the unknown outcome the app was told.
func unknownAfter(g *scriptedGateway, call *task[int], command published) string {
	g.Helper()
	err := failsWith[*OutcomeUnknownError](g, call.failed(g))
	equal(g, "command id", err.CommandID, command.cmd())
	// An app that looks for a refusal first must not find one: that would say that nothing changed.
	_, isRejected := errors.AsType[*RejectedError](error(err))
	_, isFailed := errors.AsType[*RoomError](error(err))
	check(g, "the refusal is not the error itself", !isRejected && !isFailed)
	return codeOf(g, err.Refusal)
}

func ofRoom(ri string) string {
	return fmt.Sprintf(`"ri":%q`, ri)
}

func Test_C44_a_command_that_was_sent_once_and_is_refused_changed_nothing(t *testing.T) {
	forEach(t, refusalCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.reply(g.untilSent("cmd/add", 1), refusalReply(code))
		equal(g, "refusal", refusedWith(g, adding), code)
	})
}

func Test_C44_a_command_succeeds_when_one_copy_is_refused_and_the_other_runs(t *testing.T) {
	forEach(t, refusalCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)

		// The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
		second := g.untilSent("cmd/add", 2)
		g.wait(time.Second)
		g.reply(second, refusalReply(code))
		check(g, "the command waits", !adding.isOver())

		// The app hears at once of a room that is gone, and the command still gets its own reply.
		isGone := code == "room-not-found" || code == "stale-room" || code == "not-member"
		equal(g, "closed", room.ClosedReason() != "", isGone)
		g.wait(5 * time.Second)
		equal(g, "copies while the reply to one is on its way", len(g.sent("cmd/add")), 2)
		g.reply(second, okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_C44_a_command_of_which_every_copy_is_refused_changed_nothing(t *testing.T) {
	forEach(t, refusalCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply("handler-error"))
		check(g, "the command waits", !adding.isOver())
		g.reply(second, refusalReply(code))
		equal(g, "refusal", refusedWith(g, adding), code)
	})
}

func Test_C44_a_command_has_an_unknown_outcome_when_one_copy_is_refused_and_the_other_gets_no_reply(t *testing.T) {
	forEach(t, refusalCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{RequestTimeout: 10 * time.Second})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply(code))
		g.wait(6900 * time.Millisecond)
		check(g, "the command waits", !adding.isOver())
		g.wait(200 * time.Millisecond)
		equal(g, "refusal", unknownAfter(g, adding, second), code)
	})
}

func Test_C44_a_command_has_an_unknown_outcome_soon_when_only_a_copy_of_the_connection_before_has_no_reply(t *testing.T) {
	forEach(t, refusalCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.untilSent("cmd/add", 1)
		g.reconnected(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply(code))
		g.wait(2900 * time.Millisecond)
		check(g, "the gateway can pass on a reply to the first copy", !adding.isOver())
		g.wait(200 * time.Millisecond)
		equal(g, "refusal", unknownAfter(g, adding, second), code)
	})
}

func Test_C44_a_reply_that_the_gateway_passes_on_from_the_connection_before_is_not_taken_for_the_last_one(t *testing.T) {
	forEach(t, []string{"ok", "nope"}, func(g *scriptedGateway, last string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		first := g.untilSent("cmd/add", 1)
		g.reconnected(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		second := g.untilSent("cmd/add", 2)
		g.reply(first, refusalReply("not-committed"))
		g.wait(2 * time.Second)
		check(g, "the command waits", !adding.isOver())
		if last == "ok" {
			g.reply(second, okReply("5"))
			equal(g, "result", adding.succeeded(g), 5)
		} else {
			g.reply(second, refusalReply(last))
			equal(g, "refusal", refusedWith(g, adding), last)
		}
	})
}

func Test_C44_a_reply_passed_on_before_the_command_is_sent_again_does_not_count_for_the_copies_after_it(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{RequestTimeout: 20 * time.Second})
		adding := g.requesting(room, "add", nil)
		first := g.untilSent("cmd/add", 1)
		g.reconnected(acceptance{})
		g.reply(first, unavailableReply)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		third := g.untilSent("cmd/add", 3)
		g.reply(third, refusalReply("not-committed"))
		g.wait(5 * time.Second)
		check(g, "one of the two copies on this connection has no reply yet", !adding.isOver())
		g.reply(third, okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_C44_a_command_has_the_same_outcome_whichever_of_a_refusal_and_a_limit_comes_first(t *testing.T) {
	var orders []string
	for _, code := range append([]string{"not-joined"}, limitCodes...) {
		orders = append(orders, "not-committed, "+code, code+", not-committed")
	}
	forEach(t, orders, func(g *scriptedGateway, answers string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.untilSent("cmd/add", 1)
		g.reconnected(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		third := g.untilSent("cmd/add", 3)
		for answer := range strings.SplitSeq(answers, ", ") {
			g.reply(third, refusalReply(answer))
		}
		g.wait(2900 * time.Millisecond)
		check(g, "the command waits", !adding.isOver())
		g.wait(200 * time.Millisecond)
		equal(g, "refusal", unknownAfter(g, adding, third), "not-committed")
		equal(g, "copies", len(g.sent("cmd/add")), 3)
	})
}

func Test_a_command_is_sent_again_on_the_next_connection_after_one_of_its_copies_was_refused(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply("not-committed"))
		g.reconnected(acceptance{})
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		third := g.untilSent("cmd/add", 3)
		equal(g, "id", third.cmd(), second.cmd())
		g.reply(third, okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)
	})
}

func Test_a_command_is_sent_again_when_one_copy_is_refused_and_the_room_cannot_be_reached_for_the_other(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply("not-committed"))
		g.wait(4 * time.Second)
		g.reply(second, unavailableReply)
		third := g.untilSent("cmd/add", 3)
		check(g, "it is sent again soon", third.at-second.at <= 4200*time.Millisecond)

		// The copy for which the room could not be reached may have run.
		g.reply(third, refusalReply("nope"))
		g.wait(3100 * time.Millisecond)
		equal(g, "refusal", unknownAfter(g, adding, second), "nope")
	})
}

func Test_C44_a_command_changed_nothing_when_one_copy_is_refused_and_the_gateway_did_nothing_with_the_other(t *testing.T) {
	forEach(t, append([]string{"not-joined"}, limitCodes...), func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply("not-committed"))
		g.reply(second, refusalReply(code))
		equal(g, "refusal", refusedWith(g, adding), "not-committed")
		equal(g, "reason", room.ClosedReason(), ClosedReason(""))
		joins := 1
		if code == "not-joined" {
			joins = 2
		}
		equal(g, "joins", len(g.sent("sys/join")), joins)
	})
}

func Test_a_command_of_a_room_that_closed_while_the_client_was_away_has_an_unknown_outcome(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.untilSent("cmd/add", 1)
		g.reconnected(acceptance{})
		g.reply(g.untilSent("sys/join", 2), noRoomReply)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, notJoinedReply)
		g.wait(3100 * time.Millisecond)
		equal(g, "refusal", unknownAfter(g, adding, second), "not-joined")
		equal(g, "reason", room.ClosedReason(), ReasonLost)
	})
}

func Test_a_copy_the_gateway_did_nothing_with_leaves_no_doubt(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.reply(g.untilSent("cmd/add", 1), notJoinedReply)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(g.untilSent("sys/join", 2), joinedReply)
		g.reply(g.untilSent("cmd/add", 2), refusalReply("not-member"))
		equal(g, "refusal", refusedWith(g, adding), "not-member")
	})
}

func Test_a_page_of_history_that_is_refused_says_why_however_often_it_was_asked_for(t *testing.T) {
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		reading := start(func() (HistoryPage, error) { return room.History(g.Context(), nil) })
		g.reply(g.untilSent("sys/history", 2), refusalReply("not-member"))
		equal(g, "refusal", codeOf(g, reading.failed(g)), "not-member")
		equal(g, "reason", room.ClosedReason(), ReasonRemoved)
	})
}

// A room that was created again

func Test_C45_a_stale_command_does_not_end_the_room_that_was_created_in_place_of_its_own(t *testing.T) {
	const inNewRoom = `,"ri":"i2","se":"e1","at":0`
	createdAgain := snapshotOf("e1", 0, 100, ofRoom("i2"))
	for _, test := range []struct{ mayHaveRun, isLost bool }{{false, false}, {false, true}, {true, false}, {true, true}} {
		t.Run(fmt.Sprintf("may have run %t, snapshot lost %t", test.mayHaveRun, test.isLost), func(t *testing.T) {
			scripted(t, func(g *scriptedGateway) {
				_, room := g.joined(Options{})
				seen := watch(room)
				adding := g.requesting(room, "add", nil)
				first := g.untilSent("cmd/add", 1)
				if test.mayHaveRun {
					g.reconnected(acceptance{})
				} else {
					g.reply(first, notJoinedReply)
				}
				if !test.isLost {
					g.deliver(createdAgain)
				}
				g.reply(g.untilSent("sys/join", 2), joinedReply+inNewRoom)
				second := g.untilSent("cmd/add", 2)
				equal(g, "room of the command", second.body["ri"], any("i1"))
				g.reply(second, refusalReply("stale-room"))
				stale := adding
				equal(g, "over", stale.isOver(), !test.mayHaveRun)
				equal(g, "reason", room.ClosedReason(), ClosedReason(""))

				if test.isLost {
					// A command the app makes now is meant for what it sees, the old room. It changes nothing and ends
					// nothing.
					adding = g.requesting(room, "add", nil)
					third := g.untilSent("cmd/add", 3)
					equal(g, "room of the command", third.body["ri"], any("i1"))
					g.reply(third, refusalReply("stale-room"))
					equal(g, "refusal", refusedWith(g, adding), "stale-room")
					equal(g, "reason", room.ClosedReason(), ClosedReason(""))

					// The room asks for the snapshot soon, and again when that one is lost too.
					firstSync := g.untilSent("sys/sync", 1)
					check(g, "it asks soon", firstSync.at-second.at <= 400*time.Millisecond)
					g.reply(firstSync, resyncedReply+inNewRoom)
					secondSync := g.untilSent("sys/sync", 2)
					check(g, "it asks again", secondSync.at-firstSync.at <= 2200*time.Millisecond)
					g.deliver(createdAgain)
					g.reply(secondSync, resyncedReply+inNewRoom)
				}
				g.deliver(changed("e1", 1, 101, ofRoom("i2")))
				equal(g, "seen", *seen, []string{"S0", "S100", "E101#1"})

				// The new room takes commands, and one that finds it gone ends it.
				commands := len(g.sent("cmd/add"))
				adding = g.requesting(room, "add", nil)
				command := g.untilSent("cmd/add", commands+1)
				equal(g, "room of the command", command.body["ri"], any("i2"))
				g.reply(command, okReply("102"))
				equal(g, "result", adding.succeeded(g), 102)
				adding = g.requesting(room, "add", nil)
				g.reply(g.untilSent("cmd/add", commands+2), refusalReply("stale-room"))
				equal(g, "refusal", refusedWith(g, adding), "stale-room")
				equal(g, "reason", room.ClosedReason(), ReasonLost)
				g.wait(3100 * time.Millisecond)
				if test.mayHaveRun {
					equal(g, "refusal", unknownAfter(g, stale, second), "stale-room")
				} else {
					equal(g, "refusal", refusedWith(g, stale), "stale-room")
				}
			})
		})
	}
}

func Test_C45_a_sync_whose_snapshot_is_lost_tells_that_the_room_was_created_again(t *testing.T) {
	const inNewRoom = `,"ri":"i2","se":"e1","at":0`
	scripted(t, func(g *scriptedGateway) {
		_, room := g.joined(Options{})
		seen := watch(room)
		syncing := g.syncing(room)
		g.reply(g.untilSent("sys/sync", 1), resyncedReply+inNewRoom)
		syncing.succeeded(g)
		adding := g.requesting(room, "add", nil)
		g.reply(g.untilSent("cmd/add", 1), refusalReply("stale-room"))
		equal(g, "refusal", refusedWith(g, adding), "stale-room")
		equal(g, "reason", room.ClosedReason(), ClosedReason(""))
		again := g.untilSent("sys/sync", 2)
		check(g, "it asks soon", again.at-g.sent("sys/sync")[0].at <= 400*time.Millisecond)
		g.deliver(snapshotOf("e1", 0, 100, ofRoom("i2")))
		g.reply(again, resyncedReply+inNewRoom)
		equal(g, "seen", *seen, []string{"S0", "S100"})
	})
}

// A limit of the gateway

func Test_C46_a_command_that_may_have_run_is_sent_again_after_a_limit_was_hit(t *testing.T) {
	forEach(t, limitCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		second := g.untilSent("cmd/add", 2)
		g.reply(second, refusalReply(code))
		third := g.untilSent("cmd/add", 3)
		equal(g, "id", third.cmd(), second.cmd())
		wait := third.at - second.at
		check(g, "after the retry interval", wait >= 3*time.Second && wait <= 3100*time.Millisecond)
		g.reply(third, okReply("5"))
		equal(g, "result", adding.succeeded(g), 5)

		// While the limit lasts, its time runs out like that of any other.
		adding = g.requesting(room, "add", nil)
		for i := 5; i < 9; i++ {
			g.reply(g.untilSent("cmd/add", i), refusalReply(code))
		}
		g.wait(4 * time.Second)
		failsWith[*OutcomeUnknownError](g, adding.failed(g))
	})
}

func Test_C46_a_command_that_was_sent_once_fails_at_once_when_a_limit_was_hit(t *testing.T) {
	forEach(t, limitCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{})
		adding := g.requesting(room, "add", nil)
		g.reply(g.untilSent("cmd/add", 1), refusalReply(code))
		equal(g, "refusal", refusedWith(g, adding), code)
	})
}

func Test_C46_a_join_that_may_have_been_accepted_is_sent_again_after_a_limit_was_hit(t *testing.T) {
	forEach(t, limitCodes, func(g *scriptedGateway, code string) {
		client := g.connected(Options{}, acceptance{})
		joining := g.joining(client, "r1", nil)
		g.reply(g.untilSent("sys/join", 2), refusalReply(code))
		check(g, "the join waits", !joining.isOver())
		third := g.untilSent("sys/join", 3)
		g.deliver(snapshotOf("e1", 0, 0))
		g.reply(third, joinedReply)
		joining.succeeded(g)
	})
}

func Test_C46_a_room_is_joined_again_later_when_its_rejoin_hits_a_limit(t *testing.T) {
	forEach(t, limitCodes, func(g *scriptedGateway, code string) {
		_, room := g.joined(Options{}, snapshotOf("e1", 0, 0, `"h":4`))
		g.reconnected(acceptance{})
		second := g.untilSent("sys/join", 2)
		g.reply(second, refusalReply(code))
		equal(g, "reason", room.ClosedReason(), ClosedReason(""))
		third := g.untilSent("sys/join", 3)
		check(g, "it is a join of its own", third.cmd() != second.cmd())
		g.expectBody(third, `{"create":false,"ri":"i1","h":4}`)
		g.deliver(snapshotOf("e1", 0, 0, `"h":4`, `"after":4`))
		g.reply(third, joinedReply)
		equal(g, "send", room.Send("add", nil), nil)
	})
}
