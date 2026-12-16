# Talk to Margo by voice

Voice runs in [one-container-per-instance hosting](autopilot-instance-containers.md) when `VOICE_LIVE_MODEL` is set
(`azd env set MARGO_VOICE_LIVE_MODEL …`): your instance answers `/voice` in Teams with your page's link, and the page
talks to that same container, over WebSocket. Items marked **verify** are product facts not confirmed against
Microsoft's documentation, and voice has not been tested against a live Voice Live resource.

## What is built

| Part | Where | Tested |
| --- | --- | --- |
| Session config, event bridge, tool calls, claim checks | [`Margo.Cloud.Voice`](../cloud/src/Margo.Cloud.Voice/) (`VoiceSession`) | Offline (`Margo.Cloud.Voice.Tests`) |
| Endpoint: page, sign-in config, WebSocket, token verification, manager check, Voice Live | `Margo.Cloud.Voice` (`VoiceEndpoints`, `VoiceService`) | A full session with real token verification and a fake Voice Live |
| Browser page: sign-in (PKCE, no library), microphone, playback, barge-in, captions | [`wwwroot/`](../cloud/src/Margo.Cloud.Instance/Voice/wwwroot/README.md) | 35 `node --test` tests and a stubbed-browser run; no real browser or microphone |
| Router voice proxy (HTTP and WebSocket) | `Margo.Cloud.Router` | Against a fake instance |

**Transport change: WebSocket to Margo, not WebRTC.** Azure Container Apps accepts only HTTP and
TCP, with no UDP, and WebRTC media needs UDP or a TURN relay. So the page sends 20 ms PCM frames
over a secure WebSocket through the router to Margo's container, which holds the Voice Live
session (WebSocket, GA). The microphone still uses the browser's WebRTC audio processing (echo
cancellation, noise suppression, gain control), and Voice Live adds its own.

WebRTC remains possible two ways:

- **Voice Live's own WebRTC,** once it is GA and item 2 of the [verification list](#verification-list) holds. Audio would go from
  the browser straight to Microsoft while the server keeps control.
- **A TURN relay,** on a host that accepts UDP.

## What you get

You open Margo's voice page (browser first, phone later), sign in once, and talk. She answers in
her own voice with low latency, knows the same things, follows the same skills and has the same
limits as Margo in Teams. Voice is another way into the same Margo, not a second assistant.

## Requirements

1. **Same Margo.** The same persona file, skills, guard, state tool and not-hosted list. Voice adds
   only a short spoken-style note (short sentences, no tables, times read aloud); the persona
   file is unchanged.
2. **Same guard.** The voice model gets only Margo's function tools. Every call runs on the
   server, through the guard and `margo-state`. No MCP servers or agent bindings attached to the
   voice session, because those would run outside the guard.
3. **Only the manager.** The page signs in with Entra (authorization code with PKCE in the page; no MSAL library), for
   the `Voice.Talk` scope of the voice page's **own** app registration (`MARGO_VOICE_CLIENT_ID`), never the
   blueprint's: a token for the blueprint is what Agent 365 presents at the messaging endpoint. The server checks
   the token's signature, issuer, tenant, audience (the voice app), scope and object ID, then looks up the instance's
   manager, and only then continues; anyone else is refused before any token is exchanged or anything is read. With a
   voice app there is no on-behalf-of exchange: in `obo` mode the manager's sources report blocked.
4. **No approval by voice.** This version takes no actions, by voice or otherwise. A spoken "yes" can be misheard,
   said by someone else in the room, or replayed; any future approval must be on something that shows the exact
   payload, never by voice alone (AGENTS.md ties approval to one exact action, payload and revision).
5. **Low latency.** Target under about 800 ms to first audio for conversation. A Work IQ lookup
   takes seconds, so she says a short progress line ("checking your calendar") while it runs.
6. **Her own voice**, as a custom voice under Microsoft's Limited Access rules, with an interim
   built-in voice until it is approved.
6a. **Same requests.** The session's instructions end with the manager's open requests (the `request_state.py`
   digest, read when the session starts), so "where are we on the launch?" has the same answer as in chat
   ([requests and sub-tasks](how-to/requests-and-sub-tasks.md)). A spoken new request is planned in the chat, not sent
   to anyone from voice.
7. **Privacy and disclosure.** No audio or transcript is stored. The page states, in text, that Margo is an AI voice
   before the session starts. Saying so aloud at the start is an instruction to the model, not something the server
   enforces.

## Options

| | Architecture | Latency | Custom voice | Tools under our control | Status |
| --- | --- | --- | --- | --- | --- |
| **A. Voice Live** (Azure) | Managed speech-to-speech (gpt-realtime-2.1, or Microsoft's own realtime model) or a cascade, behind one API | ~300–700 ms typical for speech-to-speech | **Yes**: Azure custom voice (`azure-custom`) on the same AI Services account | Yes: function tools declared in the session, run by our server | GA over WebSocket; **WebRTC in preview**, removed from the GA Python SDK; no ephemeral browser token, so a server broker is needed |
| B. Azure OpenAI Realtime | gpt-realtime-2.1 over WebRTC, browser connects with an ephemeral key minted by our server | Lowest: WebRTC transport ~50–100 ms | **No**: built-in voices only | Tool calls arrive in the browser's data channel; a server sideband is reportedly unsupported on Azure (**verify**) | GA |
| C. Cascade on Margo's own engine | Streaming speech-to-text → today's text engine and tools → streaming text-to-speech with the custom voice | ~700–1200 ms | Yes | Yes: the existing engine, unchanged | Building blocks GA |
| D. Non-Azure TTS (ElevenLabs, Cartesia) | Cascade with a third-party voice | Fast TTS (vendor claims ~75–90 ms model time) | Yes: easy cloning | Yes | Audio and spoken Microsoft 365 content leave the Microsoft boundary: a new subprocessor and a privacy assessment, unless self-hosted (Cartesia offers self-hosting under an enterprise contract) |

## Recommendation

**Voice Live, with Margo's server in the middle, in Margo's own Azure AI Services account and region.**

- **Fast path:** speech-to-speech with gpt-realtime-2.1, or Microsoft's own realtime model if it
  measures faster in your region. That's your fast voice model.
- **Tool-heavy turns:** the same Voice Live session can use a stronger text model (a cascade),
  so briefs and lookups stay as reliable as in Teams.
- **Why it fits:** it is the only Azure-native option found that combines speech-to-speech
  latency, a custom voice, and processing inside the Microsoft boundary.

How the pieces connect, as built:

```text
Browser (Entra sign-in, mic with WebRTC audio processing)
   │  wss: hello{token}, 20 ms PCM frames            ▲ audio, captions, status, interrupt
   ▼                                                  │
Router  /i/{instance}/voice/ws  ──────────────►  Margo's container (Margo.Cloud.Voice)
                                                   │  verifies the token and the manager
                                                   │  Margo's token + the manager's on-behalf-of token
                                                   │  every tool call through the engine and guard
                                                   └──WebSocket (GA)──► Voice Live (model + voice)
```

The server owns the session, the instructions and every tool call. Calls that touch Margo's
state take the state lease only for that call, so a long conversation never blocks her other
work.

## Her own voice

1. **Choose the voice.** Either commission a voice talent (a professional voice actor) whose
   recordings become Margo's voice, or pick an Azure HD voice as her permanent voice.
   A real person's voice may only be used with that person's recorded consent; no imitation of
   anyone else.
2. **Apply for Limited Access** for professional custom voice. It is granted to customers
   managed by Microsoft account teams, for registered use cases (**verify** eligibility for this
   tenant).
3. **Record.** The talent records a consent statement, which Microsoft checks against the
   training audio, plus 300–2000 utterances (about 30 minutes to 3 hours of audio).
4. **Train and deploy** in the Foundry portal (about 10 compute hours on average) to the same
   Azure AI Services account as Voice Live. Then switch the session voice to `azure-custom` with the
   deployment's endpoint ID.
5. **Until approved,** use an Azure HD voice so everything else can ship.

Personal voice (the faster, lighter option) is a poor fit: its approved uses exclude reading
open-ended generated content, which is all Margo does.

## Phases

| Phase | Outcome | Exit evidence |
| --- | --- | --- |
| **V0. Verify** | Answers to the list below; measured p50/p95 latency in your region | Written results; recordings use fictional content only |
| **V1. Browser voice** (built) | Sign in and talk to Margo in an HD voice; read-only, same tools and guard | Guard and parity tests pass for voice turns; the AI disclosure is shown on the page |
| **V2. Her voice** | Custom voice live after Limited Access approval and training | Consent records on file; voice deployed in the same resource |
| **V3. Direct WebRTC** | Relay hop removed when Voice Live WebRTC is GA | Same tests; lower measured latency |
| **V4. Phone** (optional) | An Azure Communication Services number reaches Margo | A step-up check (caller ID can be spoofed) before any private data is spoken |

## Verification list

1. Does Voice Live accept a managed-identity (Entra) connection from the server, in your region,
   with gpt-realtime-2.1 and a custom voice together?
2. On Voice Live WebRTC, do function calls arrive on a channel the server holds, or only in the
   browser?
3. Do noise suppression, echo cancellation and semantic turn detection apply on the WebRTC path?
4. Where is audio processed under global routing, and can it be pinned to a data zone?
5. Measured latency (p50/p95, first audio and turn-taking) for speech-to-speech versus a cascade.
6. Pricing per minute for the chosen tier and the custom-voice audio rate. No estimate is made
   here.

## Legal and responsible-use duties

- **Disclose the synthetic voice** at the start of every session, and give a way to report misuse
  (Microsoft's text-to-speech code of conduct). The page shows the disclosure; the spoken one depends on the model
  following its instructions.
- **EU AI Act Article 50** transparency duties for AI systems that talk to people (dates per a
  law-firm summary; **verify** with counsel).
- **Recording consent:** some jurisdictions require every party's consent. Don't record audio;
  keep transcripts minimal, private and outside the repository.
- **Outbound calls** with an AI voice need prior consent in the US (FCC, under the TCPA). Margo
  does not place calls in this plan.

## Decisions taken (change them with the setting shown)

1. **Voice:** an Azure HD voice (`en-US-Ava:DragonHDLatestNeural`) until a custom voice is
   trained. Set `MARGO_VOICE_NAME`, and `MARGO_VOICE_ENDPOINT_ID` for a trained custom voice.
2. **Browser only.** Phone (V4) is not built.
3. **Nothing kept.** No audio or transcript is stored. Captions appear only on the person's own
   page.
4. **Limits:** 30 minutes and 60 tool calls per session (azd variables `MARGO_VOICE_MAX_SECONDS`,
   `MARGO_VOICE_MAX_TOOL_CALLS`). A tool result given to the voice model is cut at 8,000 characters (a chat turn
   allows 20,000): spoken answers need less, and realtime input costs more. There is no idle timeout: a page left
   open streams until the session limit.

## Not done yet

- **Custom voice training (V2):** needs Limited Access approval and recorded consent first.
- **Direct WebRTC (V3)** and **phone (V4).**
- **The verification list above,** run against a live Voice Live resource.
- **Entra setup by an operator:** register a single-page app (`MARGO_VOICE_CLIENT_ID`) that exposes the delegated
  `Voice.Talk` scope itself, with each instance's voice page as a redirect URI. Nothing is added to the blueprint
  (agent blueprints refuse redirect URIs, and the voice sign-in must not be a token for the blueprint). See the
  [deployment guide](autopilot-deployment.md#voice-optional).
- **Voice tool results are not marked as untrusted data** as chat tool results are, and a voice session does not
  queue behind a chat turn for the same manager (it takes the state lease per call).
- **An idle timeout** that ends a session nobody is speaking in.

## Sources

- Voice Live overview: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live
- Voice Live custom voices: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live-how-to-customize
- Voice Live WebRTC (preview): https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live-webrtc
- Voice Live Python SDK release notes: https://pypi.org/project/azure-ai-voicelive/
- Azure OpenAI Realtime over WebRTC: https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/realtime-audio-webrtc
- Professional custom voice training: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/professional-voice-train-voice
- Custom voice Limited Access: https://learn.microsoft.com/en-us/azure/foundry/responsible-ai/speech-service/text-to-speech/limited-access
- Voice talent consent: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/how-to-custom-voice-talent
- Personal voice: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/personal-voice-overview
- Text-to-speech code of conduct: https://learn.microsoft.com/en-us/legal/cognitive-services/speech-service/text-to-speech/code-of-conduct
- Voice Live telephony: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live-telephony
- FCC ruling on AI voices: https://www.fcc.gov/document/fcc-makes-ai-generated-voices-robocalls-illegal
- Container Apps ingress (HTTP and TCP only): https://learn.microsoft.com/azure/container-apps/ingress-overview
- Container Apps UDP request: https://github.com/microsoft/azure-container-apps/issues/763
