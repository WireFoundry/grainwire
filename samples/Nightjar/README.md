# GrainWire heist sample: Nightjar

A heist for two. The **agent** is in a museum at night and sees what a person there would see: one room at a time, from
the cloakroom through the main hall and the gallery to the vault. The **hacker** sits at a desk with a map of the whole
floor, three cameras, the switches and the papers. The agent finds the questions and the hacker has the answers, so
they talk: through the page, on the phone, or across the table. A heist takes about five minutes, and who wears which
coat, which painting is the fake, the code, the shutters and the guards' round differ each time.

It shows what a room does for a game that moves: two players who are told different things, a clock they share, and
nothing sent while nothing changes.

- [`Nightjar.Contracts/NightjarContract.cs`](Nightjar.Contracts/NightjarContract.cs): the commands and events,
  declared once. Its build writes [`nightjar.contract.ts`](Nightjar.WebClient/src/nightjar.contract.ts) for the page.
- [`Nightjar.Server/Heist/NightjarRoom.cs`](Nightjar.Server/Heist/NightjarRoom.cs): the room. It seats the two, runs
  the heist's clock, and sends each player what they may know.
- [`Nightjar.Server/Heist/HeistGame.cs`](Nightjar.Server/Heist/HeistGame.cs): the rules, plain code that knows
  nothing of rooms or of the time of day. [`Floor.cs`](Nightjar.Server/Heist/Floor.cs) has the walls, the doors and the
  things, [`GuardRound.cs`](Nightjar.Server/Heist/GuardRound.cs) what the guards do.
- [`Nightjar.WebClient/src`](Nightjar.WebClient/src): the page, in TypeScript on `@grainwire/client` and Three.js.
  [`heist.ts`](Nightjar.WebClient/src/heist.ts) holds what the room said, [`scene.ts`](Nightjar.WebClient/src/scene.ts)
  draws the rooms ([`gallery.ts`](Nightjar.WebClient/src/gallery.ts), [`rooms.ts`](Nightjar.WebClient/src/rooms.ts)),
  [`hand.ts`](Nightjar.WebClient/src/hand.ts) what the agent has before them, and
  [`desk.ts`](Nightjar.WebClient/src/desk.ts) the hacker's desk. [`story.ts`](Nightjar.WebClient/src/story.ts) tells the
  introduction, [`sound.ts`](Nightjar.WebClient/src/sound.ts) makes everything that is heard, and
  [`voice.ts`](Nightjar.WebClient/src/voice.ts) is the call between the two. Pictures and sounds are made in code: there
  are no model, picture or sound files.

What it shows:

| | Where |
|---|---|
| Two players who know different things | The room sends the papers, the suspicion and the radio to the hacker alone, and what the agent has read or found to the agent alone, with `Send…To`. The agent is told of a guard only while the two are in the same room. `GetSnapshot` makes each player's view by the same rules. |
| Movement without a stream of positions | A `Walk` is sent once: a path, a pace and when it starts. Both browsers and the rules work out from it where someone is. |
| A game that runs without a loop | The rules say when the next thing happens: a guard turns, a loop ends, the camera's beam reaches the agent, the police arrive. The room sets one deadline for that moment and sleeps until then. |
| A shared clock | Every event says what the heist's clock read, and a browser asks for the time now and then. It sets its own clock by the quickest of all these messages ([`clock.ts`](Nightjar.WebClient/src/clock.ts)), so two browsers are apart by no more than the difference between their connections. |
| A player who drops | The clock stops, and both are told. When the player is back, each gets the whole scene and it goes on from the same moment. After 60 seconds, the grace period, the heist is over. |
| Two browsers that find each other | The room says who is ready to talk and passes on what the two browsers need to connect, to the partner alone. The voices then go from browser to browser and never to the server. |
| A seat nobody can take | There are no accounts. The page makes up a secret and sends it as the token, and the player id is a hash of it ([`SeatAuthenticator.cs`](Nightjar.Server/SeatAuthenticator.cs)), so whoever reads an id in the list of members cannot sit down as that player. |

## Run it

You need the .NET 11 SDK and Node.js. Run the commands from the repository root.

Build the TypeScript client once, then the page, which is written into the server's `wwwroot`:

```bash
cd clients/ts && npm ci && npm run build && cd ../..
cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run build && cd ../../..
```

Start the server:

```bash
dotnet run -f net11.0 --project samples/Nightjar/Nightjar.Server
```

From now on the server's build also builds the page when something it is made of has changed
([`page.proj`](Nightjar.WebClient/page.proj)), so after a `git pull` this one command is enough. Only when
the npm packages or `clients/ts` have changed, run the two lines above again.

Open <http://localhost:5500>, choose a side, and open the link it gives you in a second tab, or send it to someone who
can reach your computer. Two tabs of one browser are two players. When the second player is there, both see a short
introduction, which can be skipped. Then the page tells each of the two how to play, and the heist begins when both have
pressed "I am ready".

`npm run dev` in `Nightjar.WebClient` serves the page with hot reload on another port and forwards `/mqtt` to the
server.

## How to play

The page says the same: before the heist, with the "How to play" button during it, and in one line on the screen with
what to do next ([`howto.ts`](Nightjar.WebClient/src/howto.ts), [`tips.ts`](Nightjar.WebClient/src/tips.ts)). After an
alarm, each of the two is told what to do better.

Click or tap the floor to walk, and a thing to walk up to it, or use the Tab key for buttons that do the same. Keep out
of the guards' torches and the camera's green beam. The hacker sees both guards on the map and hears them on the radio.

1. **The cloakroom.** The memo on the counter names a person. The hacker's book has the number of that person's coat,
   and some names in it sound alike. The key card is in the pocket.
2. **The main hall.** The hacker says when both guards are elsewhere and switches the lights off, for 20 seconds. In the
   dark the guards see less far.
3. **The gallery.** One of the four paintings differs in one detail from the hacker's catalogue. Behind it are the three
   symbols of the vault. Looping camera 1 blinds it for 20 seconds, and then it needs 10 to tape a new loop. A locked
   corridor door keeps one guard out, but not for long before they get suspicious.
4. **The vault.** The hacker's note has the digit for each symbol.
5. **The way out.** With the Lark in the agent's hands four shutters come down, and the police are 90 seconds away. Each
   shutter shows two symbols, and the hacker has to find their breaker among eight that look alike. A wrong one jams them
   all for eight seconds.

When the needle on the hacker's desk reaches the end, the alarm goes off, and the agent starts again from the door of the
room. What the two have solved stays solved. When the police are faster, they can try the way out again.

## Sound and picture

The page makes sounds from the first click on: no browser lets it earlier. The agent hears their own steps, those of a
guard in the same room, and the switches the hacker throws. The hacker hears the desk and the guards' radio. The heart
under it beats faster as a guard comes near the agent, or as the needle on the desk goes up. No sound says something a
player needs that is not on their screen, so the heist can be played without it. A tab in the background is silent.

The button with the loudspeaker turns the sound off and on, and "How to play" has the volume. The same page has **Simple
picture**: no shadows, no reflections in the floors, no glow around the lights. It takes about half the time to draw. A
computer that stays too slow although the picture is less sharp gets it by itself, unless the player has set it. Both
settings are kept in the browser.

The agent's picture is drawn about 60 times a second, the hacker's desk about 30 times. Every room has the same number of
lights, dark ones included, because a shader is built for one number of lights, and Safari draws nothing while it builds
one. So all rooms share about 30 shaders, which are built before the heist begins. In a change to a room, make a light
dark and do not take it out of the scene.

On a phone held upright the hacker's desk fits on the screen: the needle becomes a bar over the map, and the cameras are
behind a tab.

## Voice

"Talk through the page", or the button with the microphone during the heist, asks for the microphone and joins the call.
Nobody is in it without having pressed it. The same button then turns the microphone off and on. "Hang up" is at the top
while How to play or another sheet is open, and leaving the heist leaves the call too. Both work while the server is away.
A microphone that was turned off stays off, also when the page is loaded again, until the player turns it on. Who has no
microphone can still listen. A light under the microphone shows how loud each of the two is.

The call is WebRTC, encrypted from browser to browser. The room only introduces them
([`voice.ts`](Nightjar.WebClient/src/voice.ts), `talk` and `signal` in the contract), so the call goes on while one of
the two has lost the server. Two things about it:

- **Each browser learns the other's IP address.** That is how they reach each other. Send the link to people you know.
- **On an iPhone the game's own sounds get quieter during the call**, a
  [fault in Safari](https://bugs.webkit.org/show_bug.cgi?id=236219).

### It needs https

A browser gives a page the microphone only at an `https` address or at `localhost`. At `http://192.168.…` the game runs,
and says that there is no voice. For two devices at home, the shortest way is a tunnel, which gives the server on your
computer an `https` address for as long as it runs. With Cloudflare's, which needs no account:

```bash
brew install cloudflared                          # on a Mac; elsewhere from Cloudflare's downloads
cloudflared tunnel --url http://localhost:5500    # beside the running server
```

It prints an address that ends in `trycloudflare.com`. Open the game there, on both devices, and make the heist there, so
that the link has that address. Whoever knows the address can reach your server, and what the page and the server tell
each other passes through Cloudflare. The voices do not. It is meant for trying things out:
[Quick Tunnels](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/).

If the browser does not find the address, ask another name server for it: `dig +short <name>.trycloudflare.com @1.1.1.1`.
When that one knows it, set `1.1.1.1` as the DNS server on both devices, or try it from a mobile network.

### Between two networks

In one network the browsers find each other without help. In two, each has to learn its public address from a STUN
server, and where a network lets nothing in, a TURN server has to pass the voices on. The sample asks no server of anybody
else, so for that you name your own. [coturn](https://github.com/coturn/coturn) is both:

| Setting | What it is |
|---|---|
| `Nightjar:Stun` | `stun:play.example.com` |
| `Nightjar:Turn` | `turn:play.example.com` |
| `Nightjar:TurnSecret` | The secret both servers know: `static-auth-secret` in coturn, with `use-auth-secret`. A player gets a password made from it, which holds for six hours. |

Whoever makes a heist gets such a password, so the TURN server has to refuse what is not a call between two players. In
coturn, deny the private, loopback and link-local addresses as peers (`denied-peer-ip`, `no-multicast-peers`), or it is a
way into the network it stands in, and set `user-quota` and `total-quota`.

Without them, and when nothing helps, the page says after a while that the two do not reach each other, and they can use the
phone.

## Things to try

- **Read the wire.** Open the DevTools of the agent's tab and look at the frames of the WebSocket. Neither
  the code nor the catalogue is there, nor are the guards in the other rooms.
- **Drop out.** Turn off one browser's network (DevTools → Network → Offline) while the agent walks. Both stand still.
  Turn it on again.
- **Compare the two.** Open both pages with `?debug` (`http://localhost:5500/?debug#/h/…`): it shows the heist's clock,
  where the agent is, and how long a picture takes.

## Put it online

[`Dockerfile`](Dockerfile) makes one image of the page and the server, which runs wherever a container does. From the
repository root:

```bash
docker build -f samples/Nightjar/Dockerfile -t nightjar .
docker run --rm -p 127.0.0.1:5500:8080 nightjar
```

It is then on http://localhost:5500, for this machine only: the container speaks plain HTTP, and a player's secret must not
cross a network that way. To let others in:

- **One server, and only one.** A heist is in the memory of the server that made it, and this one knows no other. A
  restart ends the heists that are being played. For more servers, see [Hosting](../../docs/hosting.md#several-of-those).
- **HTTPS in front of it**, from the host or a proxy that lets WebSockets through on `/mqtt` and cuts no connection that
  is quiet for a minute. The page then connects with `wss://` by itself.
- **A limit for everyone together.** Anyone can make up a secret, so the limits for each player hold nobody back.
  `Nightjar__MaxConnections` (1,000 unless set) is how many players the server takes. Up to 100 more may be connected
  without being let in yet. `Nightjar__MaxTotalOutgoingBytes` (64 MiB) is what may wait for all of them on slow
  networks. Who comes when it is full is told to try again later.
- **A limit for the heists.** `Nightjar__MaxHeists` (500 unless set) is how many there can be at once, and a connection is
  in one of them at most.
- **A limit for each address.** `Nightjar__MaxConnectionsPerAddress` (50 unless set) keeps one visitor from taking all the
  places: so many connections at once, twice as many in one go, and then so many new ones a minute. Players behind one
  router share an address, and an IPv6 address stands for its /56 network, which is what a home commonly has. This does
  not stop someone with many addresses, such as a whole /48 network: they can fill the server, though not its memory.
  Behind a proxy every visitor seems to have the proxy's address, so the proxy has to send `X-Forwarded-For`, and
  `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` makes the server believe it. Set that only where nobody reaches the server
  past the proxy.
- **A small machine is enough.** With 200 heists at once, a container with one CPU and 512 MB used about 180 MB.

### On a server of your own

[`deploy/compose.yaml`](deploy/compose.yaml) runs it with Docker on any Linux machine. It takes at most one CPU and 512 MB,
and writes nothing to the disk but its logs. The image comes from the workflow
[`nightjar.yml`](../../.github/workflows/nightjar.yml), so the server needs neither the source nor an SDK. Once, on
GitHub:

1. In the settings of the repository, under Secrets and variables, Actions, Variables, add `PUBLISH_GAME` with the value
   `true`, and run the workflow **Heist game** on `main`.
2. GitHub makes a new package private. In the organization's Packages, open `nightjar`, and in its settings change the
   visibility to public. Then the server needs no password to get it.

Point a name such as `play.example.com` to the server with an `A` record, copy `compose.yaml` to a folder there, and
start it in one of two ways:

- **Nothing else uses ports 80 and 443.** [Caddy](https://caddyserver.com) comes along, gets the certificate and renews it:

  ```bash
  echo "GAME_ADDRESS=play.example.com" > .env
  docker compose --profile https up -d
  ```

- **A web server runs there already.** Start the game alone. It listens on `127.0.0.1:5500` (`GAME_PORT` in `.env` changes
  the port), where only this machine reaches it:

  ```bash
  docker compose up -d
  ```

  Then add a site to the web server. For Caddy, that is `play.example.com { … }` with `reverse_proxy 127.0.0.1:5500` in it.
  For nginx, with the certificate from the tool you use there:

  ```nginx
  server {
      listen 443 ssl;
      server_name play.example.com;
      # ssl_certificate and ssl_certificate_key

      location / {
          proxy_pass http://127.0.0.1:5500;
          proxy_http_version 1.1;
          proxy_set_header Host $host;
          proxy_set_header Upgrade $http_upgrade;
          proxy_set_header Connection "upgrade";
          # Without it all players share one address, and only 20 get in.
          proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
          # nginx cuts a connection that is quiet for 60 seconds, and a quiet player shows a sign of life as often.
          proxy_read_timeout 180s;
      }
  }
  ```

For a new version, run `docker compose pull && docker compose up -d` (with `--profile https`, if you started it so). It
ends the heists that are being played.

## What the sample leaves out

- **Heists that outlive the server.** The room has no storage provider: a heist lasts minutes.
- **A seat for whoever closes the tab.** The secret is kept for the tab: a reload finds the seat again, a closed tab
  does not.
- **The dashboard.** It shows a room's whole state, and so the code, to whoever opens it.

## Develop

The rules and the server are covered by tests in `tests/GrainWire.Tests`:
[`NightjarRulesTests.cs`](../../tests/GrainWire.Tests/NightjarRulesTests.cs), with a pair that plays 150 whole heists by
script and 300 random heists that check what each side is told, and
[`NightjarServerTests.cs`](../../tests/GrainWire.Tests/NightjarServerTests.cs), over the wire.

The page has browser tests, [`heist.spec.ts`](Nightjar.WebClient/e2e/heist.spec.ts): two browsers play a whole heist
although one drops out on the way, neither is ever sent the other's secrets, both show the agent at the same place,
the hacker's desk fits on a phone, an alarm is heard by both and sends the agent back to the door, and the two hear each
other through the page, with a microphone the browser makes up. `npm run e2e` in `Nightjar.WebClient` builds the page and
starts the server on ports of its own (run `npm ci` and `npx playwright install chromium` once first). They take about
eight minutes on a machine without a graphics card.

`dotnet build -p:SkipPage=true` leaves the page as it is, for work on the rules alone.
