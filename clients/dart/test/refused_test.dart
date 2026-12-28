import 'dart:async';

import 'package:grainwire/grainwire.dart';
import 'package:test/test.dart';

import 'support/scripted_gateway.dart';

// What a refusal means for a command that was sent more than once, for a room that was created again, and for a limit that
// passes, against a gateway the test scripts.

const joinedReply = {'status': 'ok', 'code': 'joined'};

/// The server's refusal with this code.
Json refusalWith(String code) => {
  'status': const {'nope', 'forbidden', 'rate-limited', 'too-many-requests'}.contains(code) ? 'rejected' : 'error',
  'code': code,
};

/// The server refuses with the first six before it looks whether it knows the command id, and with the others after it.
const refusals = [
  'room-not-found',
  'stale-room',
  'not-member',
  'forbidden',
  'unknown-command',
  'unknown-room-type',
  'nope',
  'handler-error',
  'not-committed',
];
const limits = ['rate-limited', 'too-many-requests'];

/// Runs a test once for each code, against a gateway of its own.
void scriptedEach(String description, List<String> codes, void Function(ScriptedGateway gateway, String code) body) {
  for (final code in codes) {
    scripted('$description ($code)', (gateway) => body(gateway, code));
  }
}

/// The code of the refusal the app was told, which says that nothing changed.
String refusedWith(Object? outcome) => switch (outcome) {
  RejectedException(:final code) || RoomException(:final code) => code,
  _ => fail('Not a refusal: $outcome'),
};

/// The code of the refusal beside the unknown outcome the app was told.
String unknownAfter(Outcome outcome, Published command) {
  final error = outcome.value;
  if (error is! OutcomeUnknownException) fail('The outcome is not unknown: $error');
  expect(error.commandId, command.cmd);
  return refusedWith(error.refusal);
}

/// Joins the room again on a new connection, with nothing changed in it.
void joinedAgain(ScriptedGateway gateway) {
  gateway.reconnected();
  final rejoin = gateway.untilSent('sys/join', 2);
  gateway
    ..deliver(snapshot)
    ..reply(rejoin, joinedReply);
}

void main() {
  group('a command of which a copy is refused', () {
    scriptedEach('C44: changed nothing when it was sent once', refusals, (gateway, code) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway.reply(gateway.untilSent('cmd/add', 1), refusalWith(code));
      expect(refusedWith(adding.value), code);
    });

    scriptedEach('C44: succeeds when the other copy runs', refusals, (gateway, code) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));

      // The first copy takes longer than the retry interval and fails then. The second one is running meanwhile.
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..pass(1000)
        ..reply(second, refusalWith(code));
      expect(adding.value, isNull);

      // The app hears at once of a room that is gone, and the command still gets its own reply.
      expect(room.isClosed, const {'room-not-found', 'stale-room', 'not-member'}.contains(code));
      gateway.pass(5000);
      expect(gateway.sent('cmd/add'), hasLength(2));
      gateway.reply(second, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scriptedEach('C44: changed nothing when every copy is refused', refusals, (gateway, code) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway.reply(second, refusalWith('handler-error'));
      expect(adding.value, isNull);
      gateway.reply(second, refusalWith(code));
      expect(refusedWith(adding.value), code);
    });

    scriptedEach('C44: has an unknown outcome when the other copy gets no reply', refusals, (gateway, code) {
      final (client: _, :room) = gateway.joined(null, 10000);
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..reply(second, refusalWith(code))
        ..pass(6800);
      expect(adding.value, isNull);
      gateway.pass(300);
      expect(unknownAfter(adding, second), code);
    });

    scriptedEach('C44: has an unknown outcome soon when only a copy of the connection before has no reply', refusals, (
      gateway,
      code,
    ) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway.untilSent('cmd/add', 1);
      joinedAgain(gateway);
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..reply(second, refusalWith(code))
        ..pass(2900);
      expect(adding.value, isNull, reason: 'the gateway can pass on a reply to the first copy');
      gateway.pass(200);
      expect(unknownAfter(adding, second), code);
    });

    for (final runs in [true, false]) {
      scripted('C44: waits for the last copy after the gateway passed on a reply from the connection before '
          '(it runs: $runs)', (gateway) {
        final (client: _, :room) = gateway.joined();
        final adding = Outcome(room.request('add'));
        final first = gateway.untilSent('cmd/add', 1);
        joinedAgain(gateway);
        final second = gateway.untilSent('cmd/add', 2);
        gateway
          ..reply(first, refusalWith('not-committed'))
          ..pass(2000);
        expect(adding.value, isNull);
        gateway.reply(second, runs ? {'status': 'ok', 'd': 5} : refusalWith('nope'));
        expect(runs ? adding.value : refusedWith(adding.value), runs ? 5 : 'nope');
      });
    }

    scripted('C44: does not count a reply passed on before it is sent again for the copies after it', (gateway) {
      final (client: _, :room) = gateway.joined(null, 20000);
      final adding = Outcome(room.request('add'));
      final first = gateway.untilSent('cmd/add', 1);
      gateway
        ..reconnected()
        ..reply(first, {'status': 'error', 'code': 'unavailable'})
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), joinedReply);
      final third = gateway.untilSent('cmd/add', 3);
      gateway
        ..reply(third, refusalWith('not-committed'))
        ..pass(5000);
      expect(adding.value, isNull, reason: 'one of the two copies on this connection has no reply yet');
      gateway.reply(third, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    for (final code in ['not-joined', ...limits]) {
      for (final answers in [
        ['not-committed', code],
        [code, 'not-committed'],
      ]) {
        scripted('C44: has the same outcome whichever comes first (${answers.join(', then ')})', (gateway) {
          final (client: _, :room) = gateway.joined();
          final adding = Outcome(room.request('add'));
          gateway.untilSent('cmd/add', 1);
          joinedAgain(gateway);
          final third = gateway.untilSent('cmd/add', 3);
          for (final answer in answers) {
            gateway.reply(third, refusalWith(answer));
          }
          gateway.pass(2900);
          expect(adding.value, isNull);
          gateway.pass(200);
          expect(unknownAfter(adding, third), 'not-committed');
          expect(gateway.sent('cmd/add'), hasLength(3));
        });
      }
    }

    scripted('is sent again on the next connection', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway.reply(second, refusalWith('not-committed'));
      joinedAgain(gateway);
      final third = gateway.untilSent('cmd/add', 3);
      expect(third.cmd, second.cmd);
      gateway.reply(third, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);
    });

    scripted('is sent again when the room cannot be reached for the other', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..reply(second, refusalWith('not-committed'))
        ..pass(4000)
        ..reply(second, {'status': 'error', 'code': 'unavailable'});
      final third = gateway.untilSent('cmd/add', 3);
      expect(third.at - second.at, lessThanOrEqualTo(4200));

      // The copy for which the room could not be reached may have run.
      gateway
        ..reply(third, refusalWith('nope'))
        ..pass(3100);
      expect(unknownAfter(adding, second), 'nope');
    });

    scriptedEach('C44: changed nothing when the gateway did nothing with the other', ['not-joined', ...limits], (
      gateway,
      code,
    ) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..reply(second, refusalWith('not-committed'))
        ..reply(second, refusalWith(code));
      expect(refusedWith(adding.value), 'not-committed');
      expect(room.isClosed, isFalse);
      expect(gateway.sent('sys/join'), hasLength(code == 'not-joined' ? 2 : 1));
    });

    scripted('has an unknown outcome when its room closed while the client was away', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway
        ..untilSent('cmd/add', 1)
        ..reconnected()
        ..reply(gateway.untilSent('sys/join', 2), refusalWith('room-not-found'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway
        ..reply(second, refusalWith('not-joined'))
        ..pass(3100);
      expect(unknownAfter(adding, second), 'not-joined');
      expect(room.closedReason, ClosedReason.lost);
    });

    scripted('changed nothing when the gateway did nothing with the copy before it', (gateway) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway
        ..reply(gateway.untilSent('cmd/add', 1), refusalWith('not-joined'))
        ..deliver(snapshot)
        ..reply(gateway.untilSent('sys/join', 2), joinedReply)
        ..reply(gateway.untilSent('cmd/add', 2), refusalWith('not-member'));
      expect(refusedWith(adding.value), 'not-member');
    });

    scripted('has an unknown outcome, with the refusal, when the client is closed', (gateway) {
      final (:client, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway.reply(second, refusalWith('nope'));
      client.close();
      gateway.async.flushMicrotasks();
      expect(unknownAfter(adding, second), 'nope');
    });
  });

  scripted('a page of history that is refused says why, however often it was asked for', (gateway) {
    final (client: _, :room) = gateway.joined();
    final reading = Outcome(room.history());
    gateway.reply(gateway.untilSent('sys/history', 2), refusalWith('not-member'));
    expect(refusedWith(reading.value), 'not-member');
    expect(room.closedReason, ClosedReason.removed);
  });

  group('a room that was created again', () {
    final createdAgain = snapshotAt(0, 100, ri: 'i2');
    const inNewRoom = {'ri': 'i2', 'se': 'e1', 'at': 0};

    for (final (mayHaveRun, isLost) in [(false, false), (false, true), (true, false), (true, true)]) {
      scripted('C45: is not ended by a command of the room it replaces '
          '(may have run: $mayHaveRun, snapshot lost: $isLost)', (gateway) {
        final (client: _, :room) = gateway.joined();
        final seen = watch(room);
        var adding = Outcome(room.request('add'));
        final first = gateway.untilSent('cmd/add', 1);
        if (mayHaveRun) {
          gateway.reconnected();
        } else {
          gateway.reply(first, refusalWith('not-joined'));
        }

        final rejoin = gateway.untilSent('sys/join', 2);
        if (!isLost) gateway.deliver(createdAgain);
        gateway.reply(rejoin, {...joinedReply, ...inNewRoom});
        final second = gateway.untilSent('cmd/add', 2);
        expect(second.body['ri'], 'i1');
        gateway.reply(second, refusalWith('stale-room'));
        final stale = adding;
        expect(stale.value, mayHaveRun ? isNull : isNotNull);
        expect(room.isClosed, isFalse);

        if (isLost) {
          // A command the app makes now is meant for what it sees, the old room. It changes nothing and ends nothing.
          adding = Outcome(room.request('add'));
          final third = gateway.untilSent('cmd/add', 3);
          expect(third.body['ri'], 'i1');
          gateway.reply(third, refusalWith('stale-room'));
          expect(refusedWith(adding.value), 'stale-room');
          expect(room.isClosed, isFalse);

          // The room asks for the snapshot soon, and again when that one is lost too.
          final firstSync = gateway.untilSent('sys/sync', 1);
          expect(firstSync.at - second.at, lessThanOrEqualTo(400));
          gateway.reply(firstSync, {'status': 'ok', 'code': 'resynced', ...inNewRoom});
          final secondSync = gateway.untilSent('sys/sync', 2);
          expect(secondSync.at - firstSync.at, lessThanOrEqualTo(2200));
          gateway
            ..deliver(createdAgain)
            ..reply(secondSync, {'status': 'ok', 'code': 'resynced', ...inNewRoom});
        }

        gateway.deliver(changed(1, 101, ri: 'i2'));
        expect(seen, ['S0', 'S100', 'E101#1']);

        // The new room takes commands, and one that finds it gone ends it.
        final commands = gateway.sent('cmd/add').length;
        adding = Outcome(room.request('add'));
        final command = gateway.untilSent('cmd/add', commands + 1);
        expect(command.body['ri'], 'i2');
        gateway.reply(command, {'status': 'ok', 'd': 102});
        expect(adding.value, 102);
        adding = Outcome(room.request('add'));
        gateway.reply(gateway.untilSent('cmd/add', commands + 2), refusalWith('stale-room'));
        expect(refusedWith(adding.value), 'stale-room');
        expect(room.closedReason, ClosedReason.lost);
        gateway.pass(3100);
        expect(mayHaveRun ? unknownAfter(stale, second) : refusedWith(stale.value), 'stale-room');
      });
    }

    scripted('C45: is known from a sync whose snapshot is lost', (gateway) {
      final (client: _, :room) = gateway.joined();
      final seen = watch(room);
      unawaited(room.sync());
      final sync = gateway.untilSent('sys/sync', 1);
      gateway.reply(sync, {'status': 'ok', 'code': 'resynced', ...inNewRoom});
      final adding = Outcome(room.request('add'));
      gateway.reply(gateway.untilSent('cmd/add', 1), refusalWith('stale-room'));
      expect(refusedWith(adding.value), 'stale-room');
      expect(room.isClosed, isFalse);
      final again = gateway.untilSent('sys/sync', 2);
      expect(again.at - sync.at, lessThanOrEqualTo(400));
      gateway
        ..deliver(createdAgain)
        ..reply(again, {'status': 'ok', 'code': 'resynced', ...inNewRoom});
      expect(seen, ['S0', 'S100']);
    });
  });

  group('a limit of the gateway', () {
    scriptedEach('C46: has a command that may have run sent again until its time is up', limits, (gateway, code) {
      final (client: _, :room) = gateway.joined();
      var adding = Outcome(room.request('add'));
      final second = gateway.untilSent('cmd/add', 2);
      gateway.reply(second, refusalWith(code));
      final third = gateway.untilSent('cmd/add', 3);
      expect(third.cmd, second.cmd);
      expect(third.at - second.at, inInclusiveRange(3000, 3100));
      gateway.reply(third, {'status': 'ok', 'd': 5});
      expect(adding.value, 5);

      // While the limit lasts, its time runs out like that of any other.
      adding = Outcome(room.request('add'));
      for (var copy = 5; copy < 9; copy++) {
        gateway.reply(gateway.untilSent('cmd/add', copy), refusalWith(code));
      }

      gateway.pass(4000);
      expect(adding.value, isA<OutcomeUnknownException>());
    });

    scriptedEach('C46: refuses a command that was sent once', limits, (gateway, code) {
      final (client: _, :room) = gateway.joined();
      final adding = Outcome(room.request('add'));
      gateway.reply(gateway.untilSent('cmd/add', 1), refusalWith(code));
      expect(refusedWith(adding.value), code);
    });

    scriptedEach('C46: has a join that may have been accepted sent again', limits, (gateway, code) {
      final joining = Outcome(gateway.connected().join('counter', 'r1'));
      gateway.reply(gateway.untilSent('sys/join', 2), refusalWith(code));
      expect(joining.value, isNull);
      final third = gateway.untilSent('sys/join', 3);
      gateway
        ..deliver(snapshot)
        ..reply(third, joinedReply);
      expect(joining.value, isA<Room>());
    });

    scriptedEach('C46: has a room joined again later', limits, (gateway, code) {
      final (client: _, :room) = gateway.joined({...snapshot, 'h': 4});
      gateway.reconnected();
      final second = gateway.untilSent('sys/join', 2);
      gateway.reply(second, refusalWith(code));
      expect(room.isClosed, isFalse);
      final third = gateway.untilSent('sys/join', 3);
      expect(third.body, {'cmd': isNot(second.cmd), 'create': false, 'ri': 'i1', 'h': 4});
      gateway
        ..deliver({...snapshot, 'h': 4, 'after': 4})
        ..reply(third, joinedReply);
      room.send('add');
    });
  });
}
