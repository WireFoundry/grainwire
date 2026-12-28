//! What a refusal means for a command that was sent more than once, for a room that was created again, and for a limit that
//! passes.

use std::time::Duration;

use super::scripted::{
    Acceptance, Call, Gateway, JOINED, NO_ROOM, NOT_JOINED, Published, RESYNCED, UNAVAILABLE, assert_fails, changed,
    ok, requesting, snapshot, start, syncing, watch,
};
use crate::{ClosedReason, Data, Error, HistoryOptions, JoinOptions, Options};

/// The server refuses with the first six before it looks whether it knows the command id, and with the others after it.
const REFUSALS: [&str; 9] = [
    "room-not-found",
    "stale-room",
    "not-member",
    "forbidden",
    "unknown-command",
    "unknown-room-type",
    "nope",
    "handler-error",
    "not-committed",
];

const LIMITS: [&str; 2] = ["rate-limited", "too-many-requests"];

/// The room that was created in place of the first one.
const IN_NEW_ROOM: &str = r#""ri":"i2","se":"e1","at":0"#;

/// The server's refusal with this code.
fn refusal(code: &str) -> String {
    let is_rejected = code == "nope" || code == "forbidden" || LIMITS.contains(&code);
    format!(r#""status":"{}","code":"{code}""#, if is_rejected { "rejected" } else { "error" })
}

fn first() -> String {
    snapshot("e1", 0, 0, "")
}

fn created_again() -> String {
    snapshot("e1", 0, 100, r#""ri":"i2""#)
}

/// The code of a refusal, which says that nothing changed.
#[track_caller]
fn code_of(error: Error) -> String {
    match error {
        Error::Rejected { code, .. } | Error::Room { code, .. } => code,
        other => panic!("it is no refusal: {other:?}"),
    }
}

#[track_caller]
fn assert_refused(call: Call<Data>, code: &str) {
    assert_eq!(code_of(call.failed()), code);
}

/// Checks that the outcome is unknown, and that the refusal beside it has this code.
#[track_caller]
fn assert_unknown(call: Call<Data>, command: &Published, code: &str) {
    match call.failed() {
        Error::OutcomeUnknown { command_id, refusal: Some(refusal) } => {
            assert_eq!(command_id, command.cmd());
            assert_eq!(code_of(*refusal), code);
        }
        other => panic!("the outcome is known, or no copy was refused: {other:?}"),
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_that_was_sent_once_and_is_refused_changed_nothing() {
    for code in REFUSALS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        g.reply(&g.until_sent("cmd/add", 1).await, &refusal(code)).await;
        assert_refused(adding, code);
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_succeeds_when_one_copy_is_refused_and_the_other_runs() {
    for code in REFUSALS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;

        // The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
        let second = g.until_sent("cmd/add", 2).await;
        g.wait(1000).await;
        g.reply(&second, &refusal(code)).await;
        assert!(!adding.is_over(), "{code}");

        // The app hears at once of a room that is gone, and the command still gets its own reply.
        let is_gone = ["room-not-found", "stale-room", "not-member"].contains(&code);
        assert_eq!(room.closed_reason().is_some(), is_gone, "{code}");
        g.wait(5000).await;
        assert_eq!(g.sent("cmd/add").len(), 2, "no third copy while the reply to one is on its way");
        g.reply(&second, &ok("5")).await;
        assert_eq!(adding.succeeded().as_str(), "5");
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_of_which_every_copy_is_refused_changed_nothing() {
    for code in REFUSALS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&second, &refusal("handler-error")).await;
        assert!(!adding.is_over(), "{code}");
        g.reply(&second, &refusal(code)).await;
        assert_refused(adding, code);
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_has_an_unknown_outcome_when_one_copy_is_refused_and_the_other_gets_no_reply() {
    for code in REFUSALS {
        let g = Gateway::new();
        let options = Options::new().request_timeout(Duration::from_secs(10));
        let (_client, room, _updates) = g.joined(options, &first()).await;
        let adding = requesting(&room, "add").await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&second, &refusal(code)).await;
        g.wait(6900).await;
        assert!(!adding.is_over(), "{code}");
        g.wait(200).await;
        assert_unknown(adding, &second, code);
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_has_an_unknown_outcome_soon_when_only_a_copy_of_the_connection_before_has_no_reply() {
    for code in REFUSALS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        g.until_sent("cmd/add", 1).await;
        g.reconnected(Acceptance::default()).await;
        g.deliver(&first()).await;
        g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&second, &refusal(code)).await;
        g.wait(2900).await;
        assert!(!adding.is_over(), "the gateway can pass on a reply to the first copy: {code}");
        g.wait(200).await;
        assert_unknown(adding, &second, code);
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_reply_that_the_gateway_passes_on_from_the_connection_before_is_not_taken_for_the_last_one() {
    for runs in [true, false] {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        let sent = g.until_sent("cmd/add", 1).await;
        g.reconnected(Acceptance::default()).await;
        g.deliver(&first()).await;
        g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&sent, &refusal("not-committed")).await;
        g.wait(2000).await;
        assert!(!adding.is_over());
        if runs {
            g.reply(&second, &ok("5")).await;
            assert_eq!(adding.succeeded().as_str(), "5");
        } else {
            g.reply(&second, &refusal("nope")).await;
            assert_refused(adding, "nope");
        }
    }
}

#[tokio::test(start_paused = true)]
async fn c44_a_reply_passed_on_before_the_command_is_sent_again_does_not_count_for_the_copies_after_it() {
    let g = Gateway::new();
    let options = Options::new().request_timeout(Duration::from_secs(20));
    let (_client, room, _updates) = g.joined(options, &first()).await;
    let adding = requesting(&room, "add").await;
    let sent = g.until_sent("cmd/add", 1).await;
    g.reconnected(Acceptance::default()).await;
    g.reply(&sent, UNAVAILABLE).await;
    g.deliver(&first()).await;
    g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
    let third = g.until_sent("cmd/add", 3).await;
    g.reply(&third, &refusal("not-committed")).await;
    g.wait(5000).await;
    assert!(!adding.is_over(), "one of the two copies on this connection has no reply yet");
    g.reply(&third, &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_has_the_same_outcome_whichever_of_a_refusal_and_a_limit_comes_first() {
    for code in ["not-joined"].into_iter().chain(LIMITS) {
        for answers in [["not-committed", code], [code, "not-committed"]] {
            let g = Gateway::new();
            let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
            let adding = requesting(&room, "add").await;
            g.until_sent("cmd/add", 1).await;
            g.reconnected(Acceptance::default()).await;
            g.deliver(&first()).await;
            g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
            let third = g.until_sent("cmd/add", 3).await;
            for answer in answers {
                g.reply(&third, &refusal(answer)).await;
            }
            g.wait(2900).await;
            assert!(!adding.is_over(), "{answers:?}");
            g.wait(200).await;
            assert_unknown(adding, &third, "not-committed");
            assert_eq!(g.sent("cmd/add").len(), 3, "{answers:?}");
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_command_is_sent_again_on_the_next_connection_after_one_of_its_copies_was_refused() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    let second = g.until_sent("cmd/add", 2).await;
    g.reply(&second, &refusal("not-committed")).await;
    g.reconnected(Acceptance::default()).await;
    g.deliver(&first()).await;
    g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
    let third = g.until_sent("cmd/add", 3).await;
    assert_eq!(third.cmd(), second.cmd());
    g.reply(&third, &ok("5")).await;
    assert_eq!(adding.succeeded().as_str(), "5");
}

#[tokio::test(start_paused = true)]
async fn a_command_is_sent_again_when_one_copy_is_refused_and_the_room_cannot_be_reached_for_the_other() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    let second = g.until_sent("cmd/add", 2).await;
    g.reply(&second, &refusal("not-committed")).await;
    g.wait(4000).await;
    g.reply(&second, UNAVAILABLE).await;
    let third = g.until_sent("cmd/add", 3).await;
    assert!(third.at - second.at <= Duration::from_millis(4200));

    // The copy for which the room could not be reached may have run.
    g.reply(&third, &refusal("nope")).await;
    g.wait(3100).await;
    assert_unknown(adding, &second, "nope");
}

#[tokio::test(start_paused = true)]
async fn c44_a_command_changed_nothing_when_one_copy_is_refused_and_the_gateway_did_nothing_with_the_other() {
    for code in ["not-joined"].into_iter().chain(LIMITS) {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&second, &refusal("not-committed")).await;
        g.reply(&second, &refusal(code)).await;
        assert_refused(adding, "not-committed");
        assert_eq!(room.closed_reason(), None);
        assert_eq!(g.sent("sys/join").len(), if code == "not-joined" { 2 } else { 1 });
    }
}

#[tokio::test(start_paused = true)]
async fn a_command_of_a_room_that_closed_while_the_client_was_away_has_an_unknown_outcome() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    g.until_sent("cmd/add", 1).await;
    g.reconnected(Acceptance::default()).await;
    g.reply(&g.until_sent("sys/join", 2).await, NO_ROOM).await;
    let second = g.until_sent("cmd/add", 2).await;
    g.reply(&second, NOT_JOINED).await;
    g.wait(3100).await;
    assert_unknown(adding, &second, "not-joined");
    assert_eq!(room.closed_reason(), Some(ClosedReason::Lost));
}

#[tokio::test(start_paused = true)]
async fn a_copy_the_gateway_did_nothing_with_leaves_no_doubt() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let adding = requesting(&room, "add").await;
    g.reply(&g.until_sent("cmd/add", 1).await, NOT_JOINED).await;
    g.deliver(&first()).await;
    g.reply(&g.until_sent("sys/join", 2).await, JOINED).await;
    g.reply(&g.until_sent("cmd/add", 2).await, &refusal("not-member")).await;
    assert_refused(adding, "not-member");
}

#[tokio::test(start_paused = true)]
async fn a_page_of_history_that_is_refused_says_why_however_often_it_was_asked_for() {
    let g = Gateway::new();
    let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
    let reader = room.clone();
    let reading = start(async move { reader.history(HistoryOptions::new()).await }).await;
    g.reply(&g.until_sent("sys/history", 2).await, &refusal("not-member")).await;
    assert_eq!(code_of(reading.failed()), "not-member");
    assert_eq!(room.closed_reason(), Some(ClosedReason::Removed));
}

// A room that was created again

#[tokio::test(start_paused = true)]
async fn c45_a_stale_command_does_not_end_the_room_that_was_created_in_place_of_its_own() {
    for (may_have_run, is_lost) in [(false, false), (false, true), (true, false), (true, true)] {
        let g = Gateway::new();
        let (_client, room, updates) = g.joined(Options::new(), &first()).await;
        let seen = watch(updates).await;
        let adding = requesting(&room, "add").await;
        let sent = g.until_sent("cmd/add", 1).await;
        if may_have_run {
            g.reconnected(Acceptance::default()).await;
        } else {
            g.reply(&sent, NOT_JOINED).await;
        }
        if !is_lost {
            g.deliver(&created_again()).await;
        }
        g.reply(&g.until_sent("sys/join", 2).await, &format!("{JOINED},{IN_NEW_ROOM}")).await;
        let second = g.until_sent("cmd/add", 2).await;
        assert_eq!(second.body["ri"], "i1");
        g.reply(&second, &refusal("stale-room")).await;
        let stale = adding;
        assert_eq!(stale.is_over(), !may_have_run);
        assert_eq!(room.closed_reason(), None);

        if is_lost {
            // A command the app makes now is meant for what it sees, the old room. It changes nothing and ends nothing.
            let adding = requesting(&room, "add").await;
            let third = g.until_sent("cmd/add", 3).await;
            assert_eq!(third.body["ri"], "i1");
            g.reply(&third, &refusal("stale-room")).await;
            assert_refused(adding, "stale-room");
            assert_eq!(room.closed_reason(), None);

            // The room asks for the snapshot soon, and again when that one is lost too.
            let first_sync = g.until_sent("sys/sync", 1).await;
            assert!(first_sync.at - second.at <= Duration::from_millis(400));
            g.reply(&first_sync, &format!("{RESYNCED},{IN_NEW_ROOM}")).await;
            let second_sync = g.until_sent("sys/sync", 2).await;
            assert!(second_sync.at - first_sync.at <= Duration::from_millis(2200));
            g.deliver(&created_again()).await;
            g.reply(&second_sync, &format!("{RESYNCED},{IN_NEW_ROOM}")).await;
        }
        g.deliver(&changed("e1", 1, 101, r#""ri":"i2""#)).await;
        assert_eq!(seen.all(), ["S0", "S100", "E101#1"]);

        // The new room takes commands, and one that finds it gone ends it.
        let commands = g.sent("cmd/add").len();
        let adding = requesting(&room, "add").await;
        let command = g.until_sent("cmd/add", commands + 1).await;
        assert_eq!(command.body["ri"], "i2");
        g.reply(&command, &ok("102")).await;
        assert_eq!(adding.succeeded().as_str(), "102");
        let adding = requesting(&room, "add").await;
        g.reply(&g.until_sent("cmd/add", commands + 2).await, &refusal("stale-room")).await;
        assert_refused(adding, "stale-room");
        assert_eq!(room.closed_reason(), Some(ClosedReason::Lost));
        g.wait(3100).await;
        if may_have_run {
            assert_unknown(stale, &second, "stale-room");
        } else {
            assert_refused(stale, "stale-room");
        }
    }
}

#[tokio::test(start_paused = true)]
async fn c45_a_sync_whose_snapshot_is_lost_tells_that_the_room_was_created_again() {
    let g = Gateway::new();
    let (_client, room, updates) = g.joined(Options::new(), &first()).await;
    let seen = watch(updates).await;
    let sync = syncing(&room).await;
    let first_sync = g.until_sent("sys/sync", 1).await;
    g.reply(&first_sync, &format!("{RESYNCED},{IN_NEW_ROOM}")).await;
    sync.succeeded();
    let adding = requesting(&room, "add").await;
    g.reply(&g.until_sent("cmd/add", 1).await, &refusal("stale-room")).await;
    assert_refused(adding, "stale-room");
    assert_eq!(room.closed_reason(), None);
    let again = g.until_sent("sys/sync", 2).await;
    assert!(again.at - first_sync.at <= Duration::from_millis(400));
    g.deliver(&created_again()).await;
    g.reply(&again, &format!("{RESYNCED},{IN_NEW_ROOM}")).await;
    assert_eq!(seen.all(), ["S0", "S100"]);
}

// A limit of the gateway

#[tokio::test(start_paused = true)]
async fn c46_a_command_that_may_have_run_is_sent_again_after_a_limit_was_hit() {
    for code in LIMITS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        let second = g.until_sent("cmd/add", 2).await;
        g.reply(&second, &refusal(code)).await;
        let third = g.until_sent("cmd/add", 3).await;
        assert_eq!(third.cmd(), second.cmd());
        let wait = third.at - second.at;
        assert!(wait >= Duration::from_secs(3) && wait <= Duration::from_millis(3100), "{wait:?}");
        g.reply(&third, &ok("5")).await;
        assert_eq!(adding.succeeded().as_str(), "5");

        // While the limit lasts, its time runs out like that of any other.
        let adding = requesting(&room, "add").await;
        for copy in 5..9 {
            g.reply(&g.until_sent("cmd/add", copy).await, &refusal(code)).await;
        }
        g.wait(4000).await;
        assert_fails!(adding.failed(), Error::OutcomeUnknown { .. });
    }
}

#[tokio::test(start_paused = true)]
async fn c46_a_command_that_was_sent_once_fails_at_once_when_a_limit_was_hit() {
    for code in LIMITS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &first()).await;
        let adding = requesting(&room, "add").await;
        g.reply(&g.until_sent("cmd/add", 1).await, &refusal(code)).await;
        assert_refused(adding, code);
    }
}

#[tokio::test(start_paused = true)]
async fn c46_a_join_that_may_have_been_accepted_is_sent_again_after_a_limit_was_hit() {
    for code in LIMITS {
        let g = Gateway::new();
        let client = g.connected(Options::new(), Acceptance::default()).await;
        let joining = g.joining(&client, "r1", JoinOptions::new()).await;
        g.reply(&g.until_sent("sys/join", 2).await, &refusal(code)).await;
        assert!(!joining.is_over(), "{code}");
        let third = g.until_sent("sys/join", 3).await;
        g.deliver(&first()).await;
        g.reply(&third, JOINED).await;
        let (_room, _updates) = joining.succeeded();
    }
}

#[tokio::test(start_paused = true)]
async fn c46_a_room_is_joined_again_later_when_its_rejoin_hits_a_limit() {
    for code in LIMITS {
        let g = Gateway::new();
        let (_client, room, _updates) = g.joined(Options::new(), &snapshot("e1", 0, 0, r#""h":4"#)).await;
        g.reconnected(Acceptance::default()).await;
        let second = g.until_sent("sys/join", 2).await;
        g.reply(&second, &refusal(code)).await;
        assert_eq!(room.closed_reason(), None);
        let third = g.until_sent("sys/join", 3).await;
        assert_ne!(third.cmd(), second.cmd());
        third.assert_body(r#"{"create":false,"ri":"i1","h":4}"#);
        g.deliver(&snapshot("e1", 0, 0, r#""h":4,"after":4"#)).await;
        g.reply(&third, JOINED).await;
        room.send("add", &()).unwrap();
    }
}
