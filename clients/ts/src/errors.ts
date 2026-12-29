import type { ClosedReason } from "./protocol.js";

/** The room refused the request. Nothing changed. */
export class RejectedError extends Error {
  constructor(
    readonly code: string,
    readonly reason: string | undefined,
  ) {
    super(reason ?? code);
    this.name = "RejectedError";
  }
}

/** The request could not be processed. Nothing changed. */
export class RoomError extends Error {
  constructor(
    readonly code: string,
    readonly reason: string | undefined,
  ) {
    super(reason ?? code);
    this.name = "RoomError";
  }
}

/**
 * No reply arrived in time, or before the client was closed. Or the command was sent more than once and the server
 * refused one copy, and no reply said what became of another: `cause` is the refusal then, a RejectedError or a
 * RoomError. The command may or may not have been applied: this is not a rejection. The room's next snapshot or events
 * will show what happened.
 */
export class OutcomeUnknownError extends Error {
  constructor(
    readonly commandId: string,
    // Not ErrorOptions: an app that compiles with a "lib" before ES2022 does not have that type.
    options?: { cause?: unknown },
  ) {
    super(options?.cause === undefined ? "No reply arrived; the outcome of the request is unknown." : "Only some copies of the request were refused; its outcome is unknown.", options);
    this.name = "OutcomeUnknownError";
  }
}

/**
 * The request was not sent because there is no connection right now, or, for a `send()`, because the room has not been
 * joined again yet after a reconnect.
 */
export class NotConnectedError extends Error {
  constructor(message = "Not connected.") {
    super(message);
    this.name = "NotConnectedError";
  }
}

/**
 * The request was not sent, and trying again at once would not help: the server does not take it as it is, because the
 * MQTT QoS of `commandQos` is above what the server supports, or 1,000 messages wait for a slow connection already.
 * Nothing changed.
 */
export class NotSentError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "NotSentError";
  }
}

/** The room is closed for this client. */
export class RoomClosedError extends Error {
  constructor(readonly reason: ClosedReason | "left") {
    super(`The room is closed (${reason}).`);
    this.name = "RoomClosedError";
  }
}

/** The server refused the connection. */
export class ConnectError extends Error {
  constructor(
    message: string,
    readonly reasonCode: number | undefined,
  ) {
    super(message);
    this.name = "ConnectError";
  }
}
