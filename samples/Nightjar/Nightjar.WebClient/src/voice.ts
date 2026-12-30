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
/** The heist this tab talks in, so that a reload does not end the call. */
const KEPT = "nightjar.voice";

const newId = () => Array.from(crypto.getRandomValues(new Uint8Array(12)), (b) => b.toString(16).padStart(2, "0")).join("");

/** One attempt to reach the partner's browser. */
interface Link {
  mine: string;
  theirs: string;
  pc: RTCPeerConnection;
  timer: ReturnType<typeof setTimeout>;
  /** It came to nothing, and nobody starts another one by themselves. */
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
  let asking = false;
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
    if (!room) return;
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
    if (!link) return;
    clearTimeout(link.timer);
    link.pc.close();
    link = undefined;
    speaker.srcObject = null;
    hear.theirs = undefined;
  }

  async function start(mine: string, theirs: string): Promise<void> {
    const pc = new RTCPeerConnection({ iceServers: servers });
    const here: Link = { mine, theirs, pc, dead: false, timer: setTimeout(() => again(here), PATIENCE) };
    link = here;
    pc.onicecandidate = ({ candidate }) => {
      if (candidate?.candidate && link === here) void pass({ from: mine, to: theirs, candidate: candidate.candidate });
    };
    pc.ontrack = ({ track }) => {
      const voice = new MediaStream([track]);
      speaker.srcObject = voice;
      hear.theirs = meter(voice);
      play();
    };
    pc.onconnectionstatechange = () => {
      if (link !== here) return;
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
      failed.dead = true;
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
    if (!link || link.mine !== to || link.theirs !== from) return; // for a call that is over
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
    if (speaker.srcObject) void speaker.play().catch(() => {});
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

  /** Joins the call, or tries once more, also to get the microphone. */
  async function turnOn(): Promise<void> {
    const at = room;
    if (!at || asking || trouble === "insecure") return;
    hangUp();
    release();
    asking = true;
    changed();
    inCall(true);
    // Made at once, because a click allows it to run, and the question for the microphone may take long.
    const ears = new AudioContext();
    const got = await listen();
    asking = false;
    if (room !== at) {
      // The player has left the heist while the browser asked.
      for (const track of got?.getTracks() ?? []) track.stop();
      void ears.close();
      inCall(false);
      return;
    }

    mic = got;
    meters = ears;
    muted = held = elsewhere = false;
    if (mic) {
      hear.mine = meter(mic);
      const [track] = mic.getAudioTracks();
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
    sessionStorage.setItem(KEPT, at.id);
    renew();
  }

  function turnOff(): void {
    sessionStorage.removeItem(KEPT);
    mine = undefined;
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
    mine = undefined;
    held = false;
    elsewhere = true;
    hangUp();
    release();
  }

  return {
    turnOn,
    turnOff,
    wake: play,

    /** The microphone's button: joins the call, and from then on turns the microphone off and on. */
    press(): void {
      if (!mine || !mic || this.state === "failed") return void turnOn();
      muted = !muted;
      for (const track of mic.getAudioTracks()) track.enabled = !muted;
      next(announce);
      changed();
    },

    /** Takes part in a heist. A tab that talked in it before it was loaded again does so at once. */
    follow(joined: TypedRoom<NightjarRoom>, as: Side): void {
      room = joined;
      side = as;
      const here = () => room === joined;
      const heard = (now: CallsView | null | undefined) => {
        calls = now;
        const known = now?.[as]?.id;
        if (known && own.has(known)) held = true;
        else if (known && held) stepOut();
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
      if (sessionStorage.getItem(KEPT) === joined.id) void turnOn();
    },

    /** Leaves the heist, and the call with it. */
    leave(): void {
      room = undefined;
      calls = undefined;
      mine = undefined;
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
          return `${deaf || "Your microphone is on. "}Your partner has not joined the call yet.`;
        case "connecting":
          return `${deaf}Connecting the two of you…`;
        case "failed":
          return "Your browsers do not reach each other. Try again, or call each other on the phone.";
        case "on":
          return (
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
    get offer(): "join" | "retry" | "leave" | undefined {
      const { state } = this;
      if (trouble === "insecure" || state === "asking") return undefined;
      return state === "off" ? "join" : state === "failed" || trouble ? "retry" : "leave";
    },
  };
}
