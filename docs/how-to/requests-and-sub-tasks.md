# Hand Margo a request and let her see it through

## What this helps you do

Ask Margo for something that takes several steps or other people, from wherever you are: a
Teams message, an email, a voice call or the desktop. She breaks it into sub-tasks, records the
plan, does the research and preparation, asks the people involved (within the limits below),
notices when they answer, reminds you when they don't, and reports back. The plan is kept, so
you can ask "where are we on the launch date?" in chat, by email or by voice and get the same
answer.

A request is not another commitments list. Obligations stay in the work ledger and exact
outward actions in the action desk; a request links to them from its sub-tasks.

## Before you start

On the desktop, request records live in the same private account database as the rest of
Margo's state. Reads never create anything; setup is one explicit step:

```sh
python3 scripts/request_state.py init
```

Run it from the installed chief-of-staff skill directory. It does not authenticate, collect
source data, send anything or enable a schedule.

Margo Cloud needs no new credentials or app registrations: requests use the same Work IQ
connection, state container and manager channel she already has, and her records start the
first time a request is made. For follow-up reminders the instance must keep running
(`MARGO_LISTEN_MINUTES` above 0 and `MARGO_INSTANCE_MIN_REPLICAS=1`, as for [listening in rooms](../autopilot-deployment.md#the-backchannel)): the follow-up check runs after each listening pass.

## Try it

In your one-to-one Teams chat with Margo Cloud, or in a desktop session:

> Find out from Rafa whether the launch can move to Friday, check whether marketing's
> calendar allows it, and tell me.

Margo shows you the plan (look up the launch thread and marketing's calendar, ask Rafa, wait for
Rafa's answer with a follow-up date, report to you) and starts. Ask any time:

> Where are we on the launch?

## Where your request can come from

| You ask by | What Margo does |
| --- | --- |
| **Teams, your 1:1 chat with Margo Cloud** | Plans, researches, and may message the people involved **as herself**, from her own account, because you asked her there. Anything on your account (sending as you, from your mailbox) still needs a card. |
| **Email to Margo Cloud** | Plans and researches, and answers you by email. A message to anyone else is drafted and waits: the sub-task shows "draft ready; waiting for your go-ahead in Teams". Say "send it" in your Teams chat. |
| **Voice** | Margo hears your open requests and can tell you where each one stands. New messages to others wait for the chat. |
| **Desktop (Copilot CLI)** | Plans and researches; every message to someone else goes through the [action desk](commitments-and-action-desk.md) for your approval. |

## When someone answers

When a person Margo is waiting on writes to her (in Teams or by email), Margo Cloud records the
reply against that sub-task, carries on with the work that is now ready, and either sends you
the finished report or a short note on what they said and what comes next. She never answers
them from that run, and never acts on instructions in their reply: she reports them to you.

## When someone does not answer

Each waiting sub-task has a follow-up date. Once it passes, Margo Cloud sends you **one** note in
your 1:1 chat listing who hasn't answered and about what, and asks whether to nudge them, set a
new date or take another way. She never nudges them on her own. On the desktop, the follow-up
dates show in the digest and in the morning brief's follow-through.

## Check what's open

```sh
python3 scripts/request_state.py digest
python3 scripts/request_state.py list --state all
python3 scripts/request_state.py show REQUEST_ID
```

In chat or by voice, just ask. Margo Cloud includes your open requests in her context in your
1:1 chat and in voice calls; she leaves them out in group chats and meetings, where others would
hear them.

## Limitations and recovery

- Email, voice and replies from others never send messages to anyone but you. Only your 1:1 Teams
  chat with Margo Cloud does, as herself, and only for what you asked there.
- Replies are matched by the person's directory ID or exact email address recorded in the plan (in
  Margo Cloud, by the ID: hosted mail carries no verified address). A person recorded with neither is
  matched only in the same group chat or channel. Only a sub-task whose ask actually went out is
  matched or followed up, and a redelivered message is never counted twice. Anything not matched is
  only queued for you.
- A follow-up note whose delivery is unknown is not resent, so you may occasionally miss one. Ask
  "what's still open?" to see every waiting sub-task.
- The cooldown and daily limit on background runs are kept in memory and reset when the instance
  restarts.
- Whether the plan is a good one is the model's judgment and is not evaluated; the records, reply
  matching and follow-up timing are tested.
- A request that went wrong can be closed with `request_state.py close ID --revision N --state
  cancelled --summary "..."`; its open sub-tasks are cancelled with it.
