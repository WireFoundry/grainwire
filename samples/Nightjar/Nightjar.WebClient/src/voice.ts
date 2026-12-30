import type { TypedRoom } from "@grainwire/client";
import type { Side } from "./howto";
import type { CallSignal, CallsView, NightjarRoom } from "./nightjar.contract";
import { inCall } from "./sound";

// The call between the two. The room only introduces the browsers to each other: it tells both who is ready to talk, and
// passes on what they need to find each other. The voices go from browser to browser, encrypted, and never to the server.
//
// Each browser makes up an id for its end of the call, and a call is between two ids. When anything goes wrong, the agent's
// browser takes a new id, and both start from nothing. So there is no half finished call to repair, and what still arrives
// for the old one is recognised. The agent's browser always makes the offer, so the two never make one each.

/** Why there is no microphone. */
type Trouble = "insecure" | "denied" | "missing";

/** How the call is: one is not in it, waits for the partner, or both are and their browsers look for each other. */
type State = "off" | "asking" | "waiting" | "connecting" | "on" | "failed";

/** How long two browsers look for each other. In one network it takes less than a second. */
const PATIENCE = 15_000;
/** How long the hacker's browser waits for the agent's to start again, before it says that there is no call. */
const GRACE = 5_000;
/** How often the agent's browser starts again by itself. */
const TRIES = 3;
/** The heist this tab talks in, and "muted" after it, so that a reload neither ends the call nor opens the microphone. */
const KEPT = "nightjar.voice";
/** The ends of the call this tab has left: the room may not have heard of it before the page was loaded again. */
const LEFT = "nightjar.voice.left";

const newId = () => Array.from(crypto.getRandomValues(new Uint8Array(12)), (b) => b.toString(16).padStart(2, "0")).join("");

/** One attempt to reach the partner's browser. */
interface Link {
  mine: string;
  theirs: string;
  pc: RTCPeerConnection;
  timer: ReturnType<typeof setTimeout>;
  /** It came to nothing and is closed, and nobody starts another one by themselves. */
  dead: boolean;
}

export function createVoice(changed: () => void) {
  // Not in the page: there is nothing to see of it.
  const speaker = new Audio();
  speaker.autoplay = true;

  let room: TypedRoom<NightjarRoom> | undefined;
  let side: Side = "agent";
  let calls: CallsView | undefined | null;
  /** This browser's end of the call, while the player is in it. */
  let mine: string | undefined;
  /** Every end this page has had in this heist. */
  const own = new Set<string>();
  /** Whether the room has said that this page has the player's end, since the player joined the call here. */
  let held = false;
  /** Whether another page of the same player has it now: a tab that was duplicated has the same seat. */
  let elsewhere = false;
  let mic: MediaStream | undefined;
  let trouble: Trouble | undefined = navigator.mediaDevices ? undefined : "insecure";
  let muted = false;
  /** The question for the microphone that is open now. An answer to an older one is of no use any more. */
  let asking: object | undefined;
  /** Whether the browser does not play the partner's voice before the player has clicked something. */
  let blocked = false;
  let link: Link | undefined;
  let tries = 0;
  let servers: RTCIceServer[] = [];
  let meters: AudioContext | undefined;
  let hear: { mine?: () => number; theirs?: () => number } = {};

  const partner = () => calls?.[side === "agent" ? "hacker" : "agent"];
  const silent = () => muted || !mic;

  // One thing after the other: an address of the partner is of no use before the offer it belongs to has been read.
  let work = Promise.resolve();
  const next = (step: () => Promise<void> | void) =>
    void (work = work.then(step).catch((error: unknown) => console.warn("The voice call:", error)));

  /** Tells the room how this end of the call is. What is lost on the way is put right by the next snapshot. */
  async function announce(): Promise<void> {
    if (!room || elsewhere) return; // the call is the other tab's now
    const answer = await room.request("talk", { id: mine ?? null, muted: silent() });
    servers = answer.servers.map(({ urls, username, credential }) => (username && credential ? { urls, username, credential } : { urls }));
  }

  /** Starts, ends or keeps the call, by who is in it now. */
  async function meet(): Promise<void> {
    const theirs = mine && partner()?.id;
    if (theirs === link?.theirs && (!link || link.mine === mine)) return changed();
    if (link?.theirs !== theirs) tries = 0;
    hangUp();
    if (mine && theirs) await start(mine, theirs);
    changed();
  }

  function hangUp(): void {
    if (link) close(link);
    link = undefined;
  }

  /** Nothing is heard over it from now on, whatever still arrives for it. */
  function close({ timer, pc }: Link): void {
    clearTimeout(timer);
    pc.close();
    speaker.srcObject = null;
    hear.theirs = undefined;
    blocked = false;
  }

  async function start(mine: string, theirs: string): Promise<void> {
    const pc = new RTCPeerConnection({ iceServers: servers });
    const here: Link = { mine, theirs, pc, dead: false, timer: setTimeout(() => again(here), PATIENCE) };
    link = here;
    pc.onicecandidate = ({ candidate }) => {
      if (candidate?.candidate && link === here) void pass({ from: mine, to: theirs, candidate: candidate.candidate });
    };
    pc.ontrack = ({ track }) => {
      if (link !== here || here.dead) return;
      const voice = new MediaStream([track]);
      speaker.srcObject = voice;
      hear.theirs = meter(voice);
      play();
    };
    pc.onconnectionstatechange = () => {
      if (link !== here || here.dead) return;
      if (pc.connectionState === "connected") {
        clearTimeout(here.timer);
        tries = 0;
      }

      if (pc.connectionState === "failed") again(here);
      changed();
    };

    const [track] = mic?.getAudioTracks() ?? [];
    if (track) pc.addTrack(track, mic!);
    if (side !== "agent") return; // the offer comes from there
    // Without a microphone one can still listen.
    if (!track) pc.addTransceiver("audio", { direction: "recvonly" });
    await pc.setLocalDescription();
    await pass({ from: mine, to: theirs, offer: pc.localDescription!.sdp });
  }

  /** The two did not find each other, or lost each other. */
  function again(failed: Link): void {
    if (link !== failed) return;
    clearTimeout(failed.timer);
    const giveUp = () => {
      // An answer that comes too late must not open the microphone behind a page that says there is no call.
      failed.dead = true;
      close(failed);
      changed();
    };
    if (side !== "agent") {
      // The agent's browser notices it at about the same time, and calls again.
      failed.timer = setTimeout(giveUp, GRACE);
    } else if (++tries < TRIES) renew();
    else giveUp();
  }

  function renew(): void {
    own.add((mine = newId()));
    next(announce);
    next(meet);
    changed();
  }

  async function pass(signal: CallSignal): Promise<void> {
    // One that gets lost ends in another attempt.
    await room?.request("signal", signal).catch(() => {});
  }

  async function take({ from, to, offer, answer, candidate }: CallSignal): Promise<void> {
    if (!link || link.dead || link.mine !== to || link.theirs !== from) return; // for a call that is over
    const { pc } = link;
    if (candidate) await pc.addIceCandidate({ candidate, sdpMLineIndex: 0 });
    if (answer) await pc.setRemoteDescription({ type: "answer", sdp: answer });
    if (offer) {
      await pc.setRemoteDescription({ type: "offer", sdp: offer });
      await pc.setLocalDescription();
      await pass({ from: to, to: from, answer: pc.localDescription!.sdp });
    }
  }

  /** Measures how loud a voice is, from 0 to 1. */
  function meter(voice: MediaStream): (() => number) | undefined {
    if (!meters) return undefined;
    const ear = new AnalyserNode(meters, { fftSize: 512 });
    new MediaStreamAudioSourceNode(meters, { mediaStream: voice }).connect(ear);
    const wave = new Float32Array(ear.fftSize);
    return () => {
      ear.getFloatTimeDomainData(wave);
      const loud = Math.sqrt(wave.reduce((sum, x) => sum + x * x, 0) / wave.length);
      return Math.min(1, loud * 8);
    };
  }

  /** A browser may not play a voice before the player has clicked something. Then `wake` tries again. */
  function play(): void {
    const voice = speaker.srcObject;
    const plays = (allowed: boolean) => {
      if (speaker.srcObject !== voice || blocked === !allowed) return;
      blocked = !allowed;
      changed();
    };
    if (voice) {
      speaker.play().then(
        () => plays(true),
        (error: unknown) => error instanceof DOMException && error.name === "NotAllowedError" && plays(false),
      );
    }

    if (meters?.state === "suspended") void meters.resume().catch(() => {});
  }

  /** Asks for the microphone. Without one the player can listen. */
  async function listen(): Promise<MediaStream | undefined> {
    try {
      const got = await navigator.mediaDevices.getUserMedia({
        // The game's own sounds, too, are not for the partner: "all" is that, where a browser knows it. For others it is true.
        audio: { echoCancellation: { ideal: "all" as unknown as boolean }, noiseSuppression: true, autoGainControl: true },
      });
      trouble = undefined;
      return got;
    } catch (error) {
      trouble = error instanceof DOMException && error.name === "NotAllowedError" ? "denied" : "missing";
      return undefined;
    }
  }

  /** Lets go of the microphone. The browser stops showing that the page listens. */
  function release(): void {
    for (const track of mic?.getTracks() ?? []) track.stop();
    mic = undefined;
    hear = {};
    void meters?.close();
    meters = undefined;
    inCall(false);
  }

  /** Remembers the call for a reload. */
  function keep(): void {
    if (room) sessionStorage.setItem(KEPT, muted ? `${room.id} muted` : room.id);
  }

  /** Joins the call, or tries once more, also to get the microphone. Only the player opens one that was turned off. */
  async function turnOn(quiet = !!mine && muted): Promise<void> {
    const at = room;
    if (!at || asking || trouble === "insecure") return;
    hangUp();
    release();
    const question = (asking = {});
    changed();
    inCall(true);
    // Made at once, because a click allows it to run, and the question for the microphone may take long.
    const ears = new AudioContext();
    const got = await listen();
    if (asking !== question) {
      // The player has hung up or left the heist while the browser asked.
      for (const track of got?.getTracks() ?? []) track.stop();
      void ears.close();
      return;
    }

    asking = undefined;
    mic = got;
    meters = ears;
    muted = quiet;
    held = elsewhere = false;
    if (mic) {
      const [track] = mic.getAudioTracks();
      track!.enabled = !muted;
      hear.mine = meter(mic);
      track!.onended = () => {
        // Unplugged, or taken away in the browser's settings.
        if (mic !== got) return;
        mic = undefined;
        hear.mine = undefined;
        trouble = "missing";
        next(announce);
        changed();
      };
    }

    tries = 0;
    keep();
    renew();
  }

  function turnOff(): void {
    sessionStorage.removeItem(KEPT);
    sessionStorage.setItem(LEFT, [...own].join(" "));
    mine = asking = undefined;
    // Not when the room has heard of it: the server may be away.
    hangUp();
    release();
    next(announce);
    next(meet);
    changed();
  }

  /**
   * Leaves the call to another page of the same player, and does not tell the room: it knows. Two pages that both held on
   * to it would take it from each other for ever.
   */
  function stepOut(): void {
    sessionStorage.removeItem(KEPT);
    mine = asking = undefined;
    held = false;
    elsewhere = true;
    hangUp();
    release();
  }

  /** Turns the microphone off or on, which works without the server too. */
  function mute(): void {
    if (!mine || !mic) return;
    muted = !muted;
    for (const track of mic.getAudioTracks()) track.enabled = !muted;
    keep();
    next(announce);
    changed();
  }

  return {
    turnOn: () => turnOn(),
    turnOff,
    mute,
    wake: play,

    /** The microphone's button: joins the call, and from then on turns the microphone off and on. */
    press(): void {
      if (!mine || !mic || this.state === "failed") void turnOn();
      else mute();
    },

    /** Takes part in a heist. A tab that talked in it before it was loaded again does so at once. */
    follow(joined: TypedRoom<NightjarRoom>, as: Side): void {
      room = joined;
      side = as;
      for (const id of sessionStorage.getItem(LEFT)?.split(" ") ?? []) own.add(id);
      const here = () => room === joined;
      const heard = (now: CallsView | null | undefined) => {
        calls = now;
        const known = now?.[as]?.id;
        if (known && own.has(known)) {
          held = true;
          if (elsewhere) {
            // Said by this page just before it left the call to the other tab, which has left it too now.
            elsewhere = false;
            next(announce);
          }
        } else if (known && held) stepOut();
        next(meet);
        changed();
      };
      joined.onSnapshot((view) => {
        if (!here()) return;
        heard(view.calls);
        // Something was said while there was no connection. What another page of this player said is not for this one to
        // change, except to take the call over once, when the player joins it here.
        const known = view.calls?.[as];
        const isOthers = known && !own.has(known.id);
        if (isOthers ? mine : known?.id !== mine || (known && known.muted !== silent())) next(announce);
      });
      joined.on("calls", (now) => here() && heard(now));
      // The heist goes on after one of them was away, and their networks may be back as well.
      joined.on("scene", () => {
        if (!here() || side !== "agent" || !link?.dead) return;
        tries = 0;
        renew();
      });
      joined.on("signalled", (signal) => here() && next(() => take(signal)));
      const [kept, quiet] = sessionStorage.getItem(KEPT)?.split(" ") ?? [];
      if (kept === joined.id) void turnOn(!!quiet);
    },

    /** Leaves the heist, and the call with it. */
    leave(): void {
      room = undefined;
      calls = undefined;
      mine = asking = undefined;
      own.clear();
      held = elsewhere = false;
      hangUp();
      release();
    },

    get state(): State {
      if (asking) return "asking";
      if (!mine) return "off";
      if (!partner()) return "waiting";
      if (link?.dead) return "failed";
      return link?.pc.connectionState === "connected" ? "on" : "connecting";
    },

    /** Whether the partner hears this player, as far as it is up to the microphone. */
    get isOpen(): boolean {
      return !!mine && !silent();
    },

    /** Whether there is a microphone to turn off and on. */
    get canMute(): boolean {
      return !!mine && !!mic;
    },

    /** Whether the partner's voice waits for the player to click something. */
    get isBlocked(): boolean {
      return blocked;
    },

    /** Whether this page can have a microphone at all. */
    get isPossible(): boolean {
      return trouble !== "insecure";
    },

    get partnerIsReady(): boolean {
      return !!partner();
    },

    /** How loud the two are now, each from 0 to 1. */
    levels(): { mine: number; theirs: number } {
      return { mine: silent() ? 0 : (hear.mine?.() ?? 0), theirs: hear.theirs?.() ?? 0 };
    },

    /** What the player should know about the call. */
    get status(): string {
      if (trouble === "insecure") {
        return "To talk through the page it has to come by https: the browser gives it no microphone here. Call each other on the phone.";
      }

      const deaf =
        trouble === "denied"
          ? "The browser does not let this page use the microphone, so your partner cannot hear you. Allow it in the browser's settings for this page, and try again. "
          : trouble === "missing"
            ? "The browser finds no microphone, so your partner cannot hear you. "
            : "";
      switch (this.state) {
        case "off":
          if (elsewhere) return "You are in the call in another tab.";
          return partner() ? "Your partner is ready to talk through the page." : "Or call each other on the phone.";
        case "asking":
          return "Your browser asks whether this page may use the microphone.";
        case "waiting":
          return `${deaf || `Your microphone is ${muted ? "off" : "on"}. `}Your partner has not joined the call yet.`;
        case "connecting":
          return `${deaf}Connecting the two of you…`;
        case "failed":
          return "Your browsers do not reach each other. Try again, or call each other on the phone.";
        case "on":
          return (
            (blocked && "Your browser does not play your partner's voice yet. Click or tap anywhere to hear it.") ||
            deaf ||
            (muted
              ? "Your microphone is off."
              : partner()?.muted
                ? "You are connected. Your partner's microphone is off."
                : "You can hear each other.")
          );
      }
    },

    /** What the button under the status does, or undefined for no button. */
    get offer(): "join" | "retry" | undefined {
      const { state } = this;
      if (trouble === "insecure" || state === "asking") return undefined;
      return state === "off" ? "join" : state === "failed" || trouble ? "retry" : undefined;
    },
  };
}
