import { expect, test } from "@playwright/test";
import type { Browser, BrowserContext, Page, ViewportSize, WebSocketRoute } from "@playwright/test";

// A test's pages go on drawing until they are closed, and would slow down the next one.
const contexts: BrowserContext[] = [];
test.afterEach(async () => {
  await Promise.all(contexts.splice(0).map((context) => context.close()));
});

interface Player {
  page: Page;
  /** Everything the server has sent this browser, as text. */
  heard: () => string;
  goOffline: () => Promise<void>;
  goOnline: () => void;
  /** Keeps back what the server sends from this browser's next join on, and resolves once that join is on its way. */
  holdNextJoin: () => Promise<void>;
  /** Lets the browser have what was kept back. */
  letGo: () => void;
}

/** What the tests see and hold back of a page's calls. */
interface CallWindow {
  calls: RTCPeerConnection[];
  speakers: HTMLAudioElement[];
  /** The page's next offer or answer waits for this. */
  untilAnswer?: Promise<void>;
  isImpatient?: boolean;
  /** The page may not play a voice before somebody has clicked in it. */
  needsClick?: boolean;
}

/** A player in their own browser context, with a switch that cuts their connection like a network failure. */
async function player(browser: Browser, viewport?: ViewportSize): Promise<Player> {
  const context = await browser.newContext(viewport && { viewport });
  contexts.push(context);
  // Two pictures a second. Without a graphics card one takes long, and two browsers that draw all the time leave
  // nothing of the processor for the heist.
  await context.addInitScript(() => {
    window.requestAnimationFrame = (draw) => window.setTimeout(() => draw(performance.now()), 500);
    // Keeps the calls the page makes and what it plays them with, to measure what is heard.
    const seen = window as unknown as CallWindow;
    const calls: RTCPeerConnection[] = (seen.calls = []);
    const speakers: HTMLAudioElement[] = (seen.speakers = []);
    window.RTCPeerConnection = class extends RTCPeerConnection {
      constructor(options?: RTCConfiguration) {
        super(options);
        calls.push(this);
      }

      // The overloads of the original are of no interest here.
      override async setLocalDescription(description?: RTCLocalSessionDescriptionInit): Promise<void> {
        await seen.untilAnswer;
        return super.setLocalDescription(description);
      }
    };
    window.Audio = class extends Audio {
      constructor(source?: string) {
        super(source);
        speakers.push(this);
        if (seen.needsClick) Object.defineProperty(this, "autoplay", { value: false, writable: true });
      }

      // Browsers refuse this in a page nobody has clicked in. Here that has to be acted: for the browser, every look a test
      // takes into the page is a click.
      override play(): Promise<void> {
        return seen.needsClick ? Promise.reject(new DOMException("Click first.", "NotAllowedError")) : super.play();
      }
    };
    addEventListener("pointerdown", () => (seen.needsClick = false), true);
    // Two browsers look for each other for 15 seconds, three times. Nothing hangs on how long it is where a test lets it pass.
    const wait = window.setTimeout.bind(window);
    window.setTimeout = ((run: () => void, time?: number) =>
      wait(run, seen.isImpatient && time === 15_000 ? 500 : time)) as typeof window.setTimeout;
  });
  const page = await context.newPage();

  let offline = false;
  let joining: (() => void) | undefined;
  let held: (() => void)[] | undefined;
  const heard: Buffer[] = [];
  const open = new Set<WebSocketRoute>();
  await page.routeWebSocket(/\/mqtt$/, (socket) => {
    if (offline) {
      void socket.close();
      return;
    }

    const server = socket.connectToServer();
    server.onMessage((message) => {
      heard.push(Buffer.from(message));
      if (held) held.push(() => socket.send(message));
      else socket.send(message);
    });
    socket.onMessage((message) => {
      if (joining && Buffer.from(message).includes("sys/join")) {
        held = [];
        joining();
        joining = undefined;
      }

      server.send(message);
    });
    open.add(socket);
    socket.onClose(() => {
      open.delete(socket);
      void server.close();
    });
  });

  return {
    page,
    heard: () => Buffer.concat(heard).toString("latin1"),
    goOffline: async () => {
      offline = true;
      await Promise.all([...open].map((socket) => socket.close()));
    },
    goOnline: () => {
      offline = false;
    },
    holdNextJoin: () => new Promise((resolve) => (joining = resolve)),
    letGo: () => {
      held?.forEach((send) => send());
      held = undefined;
    },
  };
}

/**
 * Two browsers in one heist: the first makes it as the agent, the second opens the link. Both skip the introduction, and
 * read how to play.
 */
async function heist(browser: Browser, desk?: ViewportSize): Promise<{ agent: Player; hacker: Player; link: string }> {
  const agent = await player(browser);
  const hacker = await player(browser, desk);
  await agent.page.goto("/?debug");
  await agent.page.getByRole("button", { name: "Be the agent" }).click();
  const link = await agent.page.getByLabel("Link for your partner").inputValue();
  expect(link).toMatch(/#\/h\/[0-9a-f]{32}$/);

  await hacker.page.goto(link.replace("/#", "/?debug#"), { waitUntil: "commit" });
  for (const { page } of [agent, hacker]) {
    await expect(page.locator("#story")).toBeVisible();
    await page.getByRole("button", { name: "Skip" }).click();
  }

  await expect(hacker.page.getByRole("heading", { name: "You are the hacker" })).toBeVisible();
  await expect(agent.page.getByRole("heading", { name: "You are the agent" })).toBeVisible();

  // It begins when both are ready, and not before.
  await agent.page.getByRole("button", { name: "I am ready" }).click();
  await expect(hacker.page.getByText("Your partner is ready.")).toBeVisible();
  await expect(agent.page.getByText("The heist begins when your partner is ready.")).toBeVisible();
  await hacker.page.getByRole("button", { name: "I am ready" }).click();
  await expect(agent.page.locator("#sheet")).toBeHidden();
  await expect(hacker.page.locator("#sheet")).toBeHidden();
  return { agent, hacker, link };
}

/** Walks with the buttons for the keyboard: a click on the floor is a matter of the picture. */
async function walkTo(page: Page, name: string): Promise<void> {
  // The buttons are made anew in every room, and nobody sees them, so it is one step in the page.
  await page.locator(`#places [data-go="${name}"]`).evaluate((button) => (button as HTMLElement).click());
}

/** Walks to a thing and waits until the agent stands at it. */
async function goTo(page: Page, name: string): Promise<void> {
  await walkTo(page, name);
  await expect(page.locator(`#hand[data-at="${name}"]`)).toBeVisible();
}

/** Where a browser shows the agent, and how far the heist's clock is ahead of the time of day there. */
async function shown(page: Page): Promise<{ x: number; z: number; ahead: number }> {
  return page
    .locator("#debug")
    .evaluate(({ dataset: { x, z, clock, at } }) => ({ x: Number(x), z: Number(z), ahead: Number(clock) - Number(at) }));
}

/** The words of a paper's line on the hacker's desk. */
async function paper(page: Page, name: string): Promise<string[]> {
  await page.getByRole("tab", { name }).click();
  return page.locator("#paper li").allInnerTexts();
}

/** The number of the coat with the key card: the memo has a name, and the hacker's book the number. */
async function numberOfCoat(agent: Page, hacker: Page): Promise<string> {
  await goTo(agent, "memo");
  const name = /the coat of (.+)\.$/.exec(await agent.locator("#hand blockquote").innerText())![1]!;
  const line = (await paper(hacker, "Cloakroom")).find((text) => text.startsWith(name))!;
  return /\d+/.exec(line)![0];
}

/** The hacker's judgement: waits until no guard the desk shows is in one of the rooms. */
async function free(page: Page, ...rooms: string[]): Promise<void> {
  await page.waitForFunction(
    (rooms) =>
      !document
        .querySelector<HTMLElement>("#debug")!
        .dataset.guards!.split(" ")
        .some((room) => rooms.includes(room)),
    rooms,
    { polling: 100, timeout: 90_000 },
  );
}

/**
 * Waits for what a guard says on the radio. It says more than the map: what they have just begun. The page itself looks
 * for it, because the other guard may speak a moment later.
 */
async function hear(page: Page, words: string): Promise<void> {
  await page.waitForFunction(
    (words) => words.split("|").some((some) => document.querySelector("#heard")!.textContent.includes(some)),
    words,
    { polling: 100, timeout: 90_000 },
  );
}

/** Loops the camera, when Post 2 has just left for the far side of the round. */
async function loop(page: Page): Promise<void> {
  await hear(page, "Going round to the hall|Coming into the hall");
  await page.getByRole("switch", { name: "Loop camera 1" }).click();
  await expect(page.getByRole("switch", { name: "Loop camera 1" })).toBeChecked({ timeout: 5000 });
}

/**
 * Does a part of the heist, and again after an alarm: a slow machine makes slow thieves, and the rules allow for being
 * caught. What two quick ones can do is a matter for the tests of the rules.
 */
async function until(agent: Page, done: () => Promise<boolean>, attempt: () => Promise<void>): Promise<void> {
  // The screen shows nothing of what the agent has while the alarm is on.
  const isDone = async () => {
    await expect(agent.locator("#banner")).toBeHidden();
    return done();
  };
  for (let failures = 0; !(await isDone()); ) {
    try {
      await attempt();
    } catch (error) {
      if (++failures === 5) throw error;
      const { room, x, z } = await agent.locator("#debug").evaluate(({ dataset }) => ({ ...dataset }));
      console.log(`Once more in the ${room}, at ${x}, ${z}: ${String(error).split("\n")[0]}`);
    }
  }
}

test("two players bring the Lark out, although one drops out on the way, and neither browser is told the other's secrets", async ({
  browser,
}) => {
  test.setTimeout(600_000);
  const { agent, hacker } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  const known = inside.locator("#known");
  const deed = inside.locator("#hand .deed");

  // The cloakroom: the memo has a name, and the hacker's book has the number of that person's coat.
  await until(
    inside,
    async () => (await known.innerText()).includes("key card"),
    async () => {
      await free(outside, "cloakroom");
      const coat = inside.locator("#places button", { hasText: `coat ${await numberOfCoat(inside, outside)}` });
      await goTo(inside, (await coat.getAttribute("data-go"))!);
      await deed.click();
      await expect(known).toContainText("key card");
    },
  );

  // The agent's connection goes, and the heist stands still for both.
  await agent.goOffline();
  await expect(outside.getByRole("heading", { name: "Your partner's connection is gone" })).toBeVisible();
  await expect(inside.getByRole("heading", { name: "Your connection is gone" })).toBeVisible();
  const clock = () => outside.locator("#debug").evaluate(({ dataset }) => Number(dataset.clock));
  await outside.waitForTimeout(1500); // for the last picture that was still being drawn
  const stopped = await clock();
  await outside.waitForTimeout(1500);
  expect(await clock()).toBe(stopped);

  // They come back to their seat, and go on from there.
  agent.goOnline();
  await expect(outside.locator("#sheet")).toBeHidden();
  await expect(inside.locator("#sheet")).toBeHidden();
  await expect(known).toContainText("key card");

  // The hall: across in the dark, while both guards are elsewhere.
  await until(
    inside,
    async () => (await inside.locator('#places [data-go="picture-0"]').count()) > 0,
    async () => {
      if ((await inside.locator('#places [data-go="door"]').count()) === 0) {
        // Post 3 goes to and fro between the two rooms, and the coats hide the agent until the guard has left.
        await hear(outside, "Back through the hall");
        await walkTo(inside, "walk:11,6.9");
        await expect(inside.locator('#places [data-go="door"]')).toHaveCount(1);
      }

      await walkTo(inside, "walk:13.3,9.3"); // behind the desk in the lobby
      await expect.poll(async () => (await shown(inside)).z, { timeout: 10_000 }).toBeGreaterThan(9.2);
      await free(outside, "hall");
      await outside.getByRole("switch", { name: "Hall lights" }).click();
      await walkTo(inside, "door");
      await expect(inside.locator('#hand[data-at="door"]')).toHaveCount(1); // the key card opens it at once
      await walkTo(inside, "door");
      await expect(inside.locator('#places [data-go="picture-0"]')).toHaveCount(1);
    },
  );

  // The gallery: one painting is not what the catalogue says, and behind it are the symbols of the vault.
  const looked = new Set<number>();
  await until(
    inside,
    async () => (await known.innerText()).includes("vault"),
    async () => {
      const next = [0, 1, 2, 3].find((i) => !looked.has(i))!;
      await loop(outside);
      await goTo(inside, `picture-${next}`);
      const seen = (await inside.locator("#hand canvas").getAttribute("aria-label"))!;
      const lines = await paper(outside, "Paintings");
      if (!lines[next]!.replace(/\s+/g, " ").includes(seen)) {
        await deed.click();
        await expect(known).toContainText("For the vault");
      }

      looked.add(next);
      await walkTo(inside, "walk:0.9,5.2"); // behind the statue, where the guard does not look
    },
  );
  expect(looked.size).toBeGreaterThan(0);

  // The vault: the agent has the symbols, the hacker the digit for each.
  await until(
    inside,
    async () => (await inside.locator("#tip").innerText()).includes("The vault is open"),
    async () => {
      await loop(outside);
      await goTo(inside, "lock");
      await outside.getByRole("tab", { name: "Vault" }).click();
      const dials = inside.locator("#dials button");
      const symbols = await dials.evaluateAll((all) => all.map((dial) => (dial as HTMLElement).dataset.symbol!));
      expect(symbols).toHaveLength(3);
      for (const symbol of symbols) {
        const digit = await outside.locator(`#paper [data-symbol="${symbol}"] b`).innerText();
        await inside.getByRole("button", { name: `Dial under the ${symbol}` }).press(digit);
      }

      await inside.getByRole("button", { name: "Turn the handle" }).click();
      await expect(inside.locator("#tip")).toContainText("The vault is open");
    },
  );

  // Safari draws nothing while it builds a shader. All rooms and every light share a few dozen: a light that comes and
  // goes in the scene, instead of getting dark, would make them some three hundred.
  for (const page of [inside, outside])
    expect(await page.locator("#debug").evaluate(({ dataset }) => Number(dataset.shaders))).toBeLessThan(80);

  // What came over the wire by now, snapshots after the reconnect included. A page can hide nothing it was sent.
  const [toAgent, toHacker] = [agent.heard(), hacker.heard()];
  expect(toAgent).toContain('"symbols":[');
  expect(toHacker).toContain('"digit":');
  expect(toAgent).not.toMatch(/"digit"|"note"|"book"|"catalogue"|"suspicion":|"radio":/);
  expect(toHacker).not.toMatch(/"symbols"|"tickets"|"memo":"/);

  await walkTo(inside, "lock");
  await expect(inside.locator('#hand[data-at="lark"]')).toBeVisible();
  await deed.click();
  await expect(inside.locator("#countdown")).toBeVisible();

  // Out through four shutters: the agent reads two symbols, and the hacker finds their breaker.
  for (let i = 0; i < 4; i++) {
    await expect(inside.locator(`#places [data-go="shutter-${i}"]`)).toHaveCount(1);
    await goTo(inside, `shutter-${i}`);
    const plate = await inside.locator("#plate").getAttribute("data-symbols");
    await outside.locator(`#paper [data-symbols="${plate}"]`).click();
  }

  await expect(inside.getByRole("heading", { name: "The Lark is yours" })).toBeVisible();
  await expect(outside.getByRole("heading", { name: "The Lark is yours" })).toBeVisible();

  // Another heist in the same room, from the cloakroom again.
  await outside.getByRole("button", { name: "Play again" }).click();
  await expect(inside.locator("#sheet")).toBeHidden();
  await expect(inside.locator('#places [data-go="memo"]')).toHaveCount(1);
});

test("both browsers show the agent at the same place at the same time, and the desk fits on a phone", async ({ browser }) => {
  const { agent, hacker } = await heist(browser, { width: 390, height: 664 });
  // A browser sets its heist by the quickest message so far, and its first ones come while it is busy with its first
  // pictures.
  for (const place of ["coat-4", "memo", "coat-4"]) {
    await walkTo(agent.page, place);
    await agent.page.waitForTimeout(700);
  }

  // Both run on this machine and so by one time of day: what is left is how far their heists are apart. Most of it is
  // the drawing without a graphics card, which keeps a message waiting, until one gets through quickly.
  let apart = Infinity;
  await expect
    .poll(async () => {
      const [a, b] = [await shown(agent.page), await shown(hacker.page)];
      return (apart = Math.abs(a.ahead - b.ahead));
    })
    .toBeLessThan(150);
  console.log(`The two heists are ${apart.toFixed(0)} ms apart.`);

  // And they arrive at the same place, where the server says the walk ends.
  await expect
    .poll(async () => {
      const [here, there] = [await shown(agent.page), await shown(hacker.page)];
      return here.x < 10 && Math.hypot(here.x - there.x, here.z - there.z) < 0.01;
    })
    .toBe(true);

  // On the phone everything the hacker needs is in view without scrolling, whichever paper is on top.
  const desk = hacker.page;
  for (const name of ["Cloakroom", "Paintings", "Vault", "Cameras"]) {
    await desk.getByRole("tab", { name }).click();
    for (const part of ["#map", "#tip", "#heard", "[data-flip=loop]", "[data-flip=hall]", name === "Cameras" ? ".mons" : "#paper"]) {
      await expect(desk.locator(part)).toBeInViewport({ ratio: 1 });
    }
    expect(await desk.locator("#paper").evaluate((paper) => paper.scrollHeight - paper.clientHeight)).toBeLessThanOrEqual(0);
  }

  // What a player sets is kept.
  await desk.getByRole("button", { name: "Sound" }).click();
  await desk.getByRole("button", { name: "How to play" }).click();
  await expect(desk.getByLabel("Sound", { exact: true }).last()).toHaveValue("0");
  await desk.getByLabel("Simple picture").check();
  expect(await desk.evaluate(() => [localStorage.getItem("nightjar.volume"), localStorage.getItem("nightjar.simple")])).toEqual([
    "0",
    "yes",
  ]);
});

test("a player who goes back before a heist has answered, and picks again, gets the second one", async ({ browser }) => {
  const { page, holdNextJoin, letGo } = await player(browser);
  const link = page.getByLabel("Link for your partner");
  await page.goto("/");
  await page.getByRole("button", { name: "Be the agent" }).click();
  await expect(link).toBeVisible();
  await page.goBack();

  const joining = holdNextJoin();
  await page.getByRole("button", { name: "Be the agent" }).click();
  await joining;
  const first = page.url();
  await page.goBack();
  await page.getByRole("button", { name: "Be the hacker" }).click();
  await expect(page).not.toHaveURL(first);
  // What the server answers to the first join comes now, when the page wants to be in the second heist.
  await page.waitForTimeout(500);
  letGo();

  await expect(link).toHaveValue(page.url());
  await expect(page.getByText("You are not in")).toBeHidden();
  const partner = await player(browser);
  await partner.page.goto(page.url(), { waitUntil: "commit" });
  await expect(partner.page.locator("#story")).toBeVisible({ timeout: 60_000 });
});

test("an alarm sends the agent back to the door, and a third browser finds no seat", async ({ browser }) => {
  const { agent, hacker, link } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  const third = await player(browser);
  await third.page.goto(link, { waitUntil: "commit" });
  // Without a graphics card the third gallery is made while the other two are drawn, which takes up to half a minute.
  await expect(third.page.getByText("This heist has its two players already.")).toBeVisible({ timeout: 60_000 });
  await third.page.close();

  // Each is told what to do next, and can read how to play again.
  const tip = inside.locator("#tip");
  await expect(tip).toContainText(/Click or tap/);
  await inside.getByRole("button", { name: "How to play" }).click();
  await expect(inside.getByRole("heading", { name: "You are the agent" })).toBeVisible();
  await inside.getByRole("button", { name: "Back to the heist" }).click();
  await expect(inside.locator("#sheet")).toBeHidden();

  // Rummaging through a coat that is not the right one is what the guards hear.
  const right = await numberOfCoat(inside, outside);
  const wrong = inside.locator("#places button", { hasNotText: right }).filter({ hasText: "coat" }).first();
  await goTo(inside, (await wrong.getAttribute("data-go"))!);
  const alarm = inside.getByText("You start again from the door of this room.");
  // The alarm lasts eight seconds. Slow browsers need all of them, so everything it shows is watched for at once.
  const shownByAlarm = Promise.all([
    expect(alarm).toBeVisible({ timeout: 60_000 }),
    expect(outside.locator("#banner")).toBeVisible({ timeout: 60_000 }),
    expect(outside.locator("#state")).toHaveText("Alarm", { timeout: 60_000 }),
  ]);
  for (let i = 0; i < 20 && !(await alarm.isVisible()); i++) {
    await inside
      .locator("#hand .deed")
      .click({ timeout: 2000 })
      .catch(() => {});
  }

  await shownByAlarm;
  await expect(inside.locator("#banner")).toContainText("Next time,");
  await expect(outside.locator("#banner")).toContainText("Next time,");
  // Both hear it, and only the hacker has the radio.
  await expect(inside.locator("#debug")).toHaveAttribute("data-heard", /hangers.*caught/);
  await expect(outside.locator("#debug")).toHaveAttribute("data-heard", /caught/);
  await expect(outside.locator("#debug")).toHaveAttribute("data-heard", /radio/);
  await expect(inside.locator("#debug")).not.toHaveAttribute("data-heard", /radio/);
  await expect(alarm).toBeHidden();
  await expect(outside.locator("#state")).toHaveText("All quiet");
});

/** What has arrived of the partner's voice in the page's newest call, and how far the page has played it. */
const heardOf = (page: Page) =>
  page.evaluate(async () => {
    const { calls, speakers } = window as unknown as CallWindow;
    const call = calls.at(-1);
    const heard = { calls: calls.length, energy: 0, packets: 0, played: 0 };
    (await call?.getStats())?.forEach((entry) => {
      if (entry.type !== "inbound-rtp") return;
      heard.energy += entry.totalAudioEnergy;
      heard.packets += entry.packetsReceived;
    });
    const track = call?.getReceivers()[0]?.track;
    const speaker = speakers.find(({ srcObject }) => srcObject instanceof MediaStream && track && srcObject.getTracks().includes(track));
    if (speaker && !speaker.paused && !speaker.muted) heard.played = speaker.currentTime;
    return heard;
  });

/** The partner's voice arrives, and the page plays it. */
async function hears(page: Page): Promise<void> {
  await expect(page.locator("#mic")).toHaveAttribute("data-call", "on");
  // The partner's microphone beeps once a second.
  const before = await heardOf(page);
  await expect
    .poll(async () => {
      const now = await heardOf(page);
      return now.energy > before.energy + 1e-5 && now.played > before.played;
    })
    .toBe(true);
}

/** Until two seconds of the call have arrived without a beep. What was on its way may still be heard before that. */
async function hearsNothing(page: Page): Promise<void> {
  let from = await heardOf(page);
  await expect
    .poll(async () => {
      const now = await heardOf(page);
      if (now.calls !== from.calls || now.energy > from.energy + 1e-6) from = now;
      return now.packets - from.packets;
    })
    .toBeGreaterThan(100);
}

/** A new call, after the first ones, in which no sound has arrived since it began. */
async function hearsNothingInNewCall(page: Page, calls: number): Promise<void> {
  await expect
    .poll(async () => {
      const now = await heardOf(page);
      return now.calls > calls && now.packets > 100;
    })
    .toBe(true);
  expect((await heardOf(page)).energy).toBeLessThan(1e-6);
}

/** Another tab at the page's address that begins with what a tab had kept. */
async function reopened(page: Page, kept: [string, string][], needsClick = false): Promise<Page> {
  const tab = await page.context().newPage();
  await tab.addInitScript(
    ([kept, needsClick]) => {
      for (const [name, value] of kept) sessionStorage.setItem(name, value);
      (window as unknown as CallWindow).needsClick = needsClick;
    },
    [kept, needsClick] as const,
  );
  await tab.goto(page.url(), { waitUntil: "commit" });
  return tab;
}

const button = (page: Page, name: string) => page.getByRole("button", { name, exact: true });

test("the two talk through the page, and only the player opens a microphone that was turned off", async ({ browser }) => {
  const { agent, hacker } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];

  // Nobody is called without asking: one turns the microphone on, and the other is told.
  await expect(inside.locator("#mic")).toHaveAttribute("data-call", "off");
  await button(inside, "Microphone").click();
  await expect(inside.locator("#mic")).toHaveAttribute("data-call", "waiting");
  await expect(outside.locator("#toast")).toContainText("Your partner is ready to talk");
  await button(outside, "Microphone").click();
  await hears(inside);
  await hears(outside);

  // The voices do not go through the server, so they are there while it is away, and each can still stop talking.
  await agent.goOffline();
  await expect(inside.getByRole("heading", { name: "Your connection is gone" })).toBeVisible();
  await expect(outside.getByRole("heading", { name: "Your partner's connection is gone" })).toBeVisible();
  await expect(button(outside, "Mute")).toBeVisible();
  await expect(button(outside, "Hang up")).toBeVisible();
  await hears(inside);
  await hears(outside);
  await button(inside, "Mute").click();
  await hearsNothing(outside);
  await hears(inside);

  // It stays so when the server is back, and the partner can see why it is quiet.
  agent.goOnline();
  await expect(outside.locator("#sheet")).toBeHidden();
  await button(outside, "How to play and settings").click();
  await expect(outside.locator("#call-status")).toHaveText("You are connected. Your partner's microphone is off.");
  await expect(inside.locator("#mic")).toHaveAttribute("aria-pressed", "false");

  // A page that is loaded again joins the call by itself, with the microphone off as it was.
  let { calls } = await heardOf(outside);
  await inside.reload({ waitUntil: "commit" });
  await hearsNothingInNewCall(outside, calls);
  await hears(inside);

  // A tab that was duplicated has the same seat. It takes the call over, and the older one leaves it for good: if both held
  // on to it, they would take it from each other for ever.
  ({ calls } = await heardOf(outside));
  const kept = await inside.evaluate(() => Object.entries(sessionStorage));
  const copy = await reopened(inside, kept);
  await expect(inside.locator("#mic")).toHaveAttribute("data-call", "off", { timeout: 60_000 });
  await hearsNothingInNewCall(outside, calls);
  await hears(copy);
  await button(copy, "Microphone").click();
  await hears(outside);
  await inside.getByRole("button", { name: "How to play" }).click();
  await expect(inside.locator("#call-status")).toHaveText("You are in the call in another tab.");

  // Who hangs up is out of it, and the other waits.
  await button(outside, "Hang up").click();
  await expect(outside.locator("#mic")).toHaveAttribute("data-call", "off");
  await expect(copy.locator("#mic")).toHaveAttribute("data-call", "waiting");
  await button(copy, "Microphone").click();
  await button(copy, "How to play and settings").click();
  await expect(copy.locator("#call-status")).toHaveText("Your microphone is off. Your partner has not joined the call yet.");
});

test("a player without a microphone can listen, hears the partner after a click, and can hang up", async ({ browser }) => {
  const { agent, hacker } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  await hacker.page.context().addInitScript(() => {
    navigator.mediaDevices.getUserMedia = () => Promise.reject(new DOMException("Not here.", "NotAllowedError"));
  });
  await outside.reload({ waitUntil: "commit" });
  await button(inside, "Microphone").click();
  await button(outside, "Microphone").click();
  await hears(outside);
  await button(outside, "How to play and settings").click();
  await expect(outside.locator("#call-status")).toContainText("your partner cannot hear you");
  await expect(button(outside, "Try again")).toBeVisible();
  await expect(button(outside, "Mute")).toBeHidden();

  const kept = await outside.evaluate(() => Object.entries(sessionStorage));

  // Hanging up works without the server too, and the room hears of it later, also from a page that was loaded again.
  await hacker.goOffline();
  await button(outside, "Hang up").click();
  await expect(button(outside, "Hang up")).toBeHidden();
  await outside.reload({ waitUntil: "commit" });
  hacker.goOnline();
  await expect(inside.locator("#mic")).toHaveAttribute("data-call", "waiting", { timeout: 60_000 });
  await expect(outside.locator("#tip")).toBeVisible();
  await expect(outside.locator("#mic")).toHaveAttribute("data-call", "off");

  // A tab that comes back in the middle of a call, as after a restart of the browser: nobody has clicked in it yet, so the
  // browser plays nothing by itself. The page says so, and the first click is enough.
  const back = await reopened(outside, kept, true);
  await expect(back.locator("#toast")).toContainText("Click or tap anywhere to hear it.", { timeout: 60_000 });
  expect((await heardOf(back)).played).toBe(0);
  await button(back, "How to play and settings").click();
  await hears(back);
  await expect(back.locator("#call-status")).toContainText("your partner cannot hear you");
});

test("an answer that comes after the browsers have given up opens no call", async ({ browser }) => {
  const { agent, hacker } = await heist(browser);
  const [inside, outside] = [agent.page, hacker.page];
  // The hacker's browser holds its answer back until the agent's has tried three times.
  await outside.evaluate(() => {
    const page = window as unknown as CallWindow & { answer: () => void };
    page.untilAnswer = new Promise((resolve) => (page.answer = resolve));
  });
  await inside.evaluate(() => void ((window as unknown as CallWindow).isImpatient = true));
  await button(inside, "Microphone").click();
  await button(outside, "Microphone").click();
  await expect(inside.locator("#mic")).toHaveAttribute("data-call", "failed");
  expect(agent.heard()).not.toContain('"answer"');

  await outside.evaluate(() => (window as unknown as { answer: () => void }).answer());
  await expect.poll(() => agent.heard()).toContain('"answer"');
  await button(inside, "How to play and settings").click();
  await expect(inside.locator("#call-status")).toContainText("Your browsers do not reach each other.");
  const states = () => inside.evaluate(() => (window as unknown as CallWindow).calls.map((call) => call.connectionState));
  expect(await states()).toEqual(["closed", "closed", "closed"]);
  // It can be left as well as tried again.
  await expect(button(inside, "Hang up")).toBeVisible();

  await inside.evaluate(() => void ((window as unknown as CallWindow).isImpatient = false));
  await button(inside, "Try again").click();
  await hears(inside);
  await hears(outside);
});
