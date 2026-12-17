# llmledger

[![CI](https://github.com/zips/llmledger/actions/workflows/ci.yml/badge.svg)](https://github.com/zips/llmledger/actions/workflows/ci.yml)

Know what your LLM calls cost. llmledger is a small local proxy: point your app's base URL at it, and every call to OpenAI, Anthropic, OpenRouter, Ollama or any OpenAI-compatible API is passed through unchanged and written to a ledger file with its model, tokens, cost, latency and status. Then ask it where the money went.

```console
$ llmledger report --by tag
tag             calls  errors         input      cached      output      cost      p50     p95
support-bot       106       3       410,625     133,952      53,714     $1.26     1.9s    4.9s
search             96       4       161,066      34,496      16,763     $0.36    277ms    3.6s
nightly-evals      69       5        90,474       8,064      13,146     $0.10*    1.4s    2.1s
----------------------------------------------------------------------------------------------
total             271      12       662,165     176,512      83,623     $1.72*    1.3s    3.9s

* Not counted: no price for llama3.2:3b. Add them with --prices FILE.
```

That is the report for [examples/sample.jsonl](examples/sample.jsonl), a week of made-up traffic you can try the commands on.

- **No code changes.** Change the base URL, keep your SDK. Streams pass through as they arrive.
- **Every provider's token types.** Cached input, Anthropic cache writes (5-minute and 1-hour), reasoning tokens, long-prompt price tiers.
- **Costs you can fix later.** The ledger keeps token counts; the report prices them when you run it, so correcting a price corrects the history.
- **A spending cap.** `--daily-budget 20` answers further calls with a 429 once $20 is spent today. A runaway agent loop costs $20, not $2,000.
- **Private by default.** API keys are never written down (only their last four characters, to tell them apart), and prompts and replies are kept only with `--log-bodies`.
- **One file, no dependencies.** Built on .NET 8's standard library.

## Install

Download the file for your system from the [latest release](https://github.com/zips/llmledger/releases/latest), unpack it and put `llmledger` on your `PATH`. Nothing else is needed. Or run it from source with the [.NET 8 SDK](https://dotnet.microsoft.com/download):

```bash
git clone https://github.com/zips/llmledger && cd llmledger
dotnet run --project src/LlmLedger -c Release -- serve
```

## Use

```bash
llmledger serve                                         # OpenAI and Anthropic, ledger in ./llmledger.jsonl
llmledger serve --upstream http://localhost:11434       # Ollama
llmledger serve --upstream https://openrouter.ai/api    # OpenRouter
llmledger serve --daily-budget 20 --log ~/llm/ledger.jsonl
```

Then point your client at it. Your API key goes along to the provider as before.

```python
from openai import OpenAI
client = OpenAI(base_url="http://localhost:4040/v1")

import anthropic
client = anthropic.Anthropic(base_url="http://localhost:4040")
```

Most tools take the same setting, for example `OPENAI_BASE_URL=http://localhost:4040/v1` and `ANTHROPIC_BASE_URL=http://localhost:4040`.

**Tag calls** to see spend per app, feature or customer: send an `X-Ledger-Tag: support-bot` header, or, when a tool only lets you set a URL, use `http://localhost:4040/t/support-bot/v1` as the base URL.

### Reports

```bash
llmledger report                          # by model
llmledger report --by day --since 2026-12-01
llmledger report --by tag                 # or key, endpoint, status
llmledger report --json                   # for scripts and dashboards
```

Days are UTC. p50 and p95 are latencies of successful calls, to the end of the response.

### Prices

`llmledger prices` lists the built-in prices (USD per million tokens) for current OpenAI and Anthropic models, taken from their pricing pages on 2026-12-17. Prices change, so check them against your provider and override or add models with a file:

```json
{
  "gpt-6.2-sol": { "input": 2.00, "cached": 0.10, "output": 10.00 },
  "my-finetune": { "input": 3.00, "output": 12.00 },
  "llama3.2:3b": { "input": 0, "output": 0 },
  "claude-haiku-5-5": {
    "input": 0.10, "cached": 0.01, "cache_write": 0.125, "cache_write_1h": 0.20, "output": 0.50,
    "above": { "tokens": 100000, "input": 0.50, "cached": 0.05, "cache_write": 0.625, "cache_write_1h": 1.00, "output": 2.50 }
  }
}
```

```bash
llmledger report --prices my-prices.json
```

A dated name such as `gpt-6.2-sol-2026-11-20` uses the price of `gpt-6.2-sol`. Any other variant (`-mini`, `-pro`, a new version number) gets no price rather than a wrong one, and the report says which models it could not price. Batch, flex and priority tiers are not told apart.

## The ledger

One JSON line per call, easy to load into anything:

```json
{"time":"2026-12-16T14:02:11.408Z","endpoint":"/v1/messages","api":"anthropic","model":"claude-sonnet-5-5","status":200,"stream":true,"usage_reported":true,"input_tokens":2311,"cached_tokens":9408,"cache_write_tokens":0,"cache_write_1h_tokens":0,"output_tokens":418,"reasoning_tokens":0,"cost_usd":0.009743,"latency_ms":3920,"first_token_ms":512,"tag":"support-bot","key":"...k7Qe"}
```

`input_tokens` are the ones billed at the full input price; `cached_tokens` and the cache writes are billed at their own prices. Only POST requests (the calls that cost money) are recorded.

## How it works

Requests are passed on as they are, except that llmledger's own tag header is removed and responses are asked for uncompressed, so their usage can be read. Responses come back as they are, streams event by event.

One thing is added: a streamed Chat Completions request only reports its token usage if it asks for it, so llmledger sets `stream_options.include_usage` and then drops that extra final chunk before it reaches your app, so your app sees exactly what it would have. Turn this off with `--no-stream-usage`.

It listens on `127.0.0.1` only. Use `--host 0.0.0.0` to let other machines in, and only on a network you trust: anyone who can reach it can use it with their own key, and see today's spending at `/llmledger/health`.

## Develop

```bash
dotnet run --project tests/LlmLedger.Tests    # unit tests, and the proxy against a stand-in API
```

CI runs the tests on Linux and Windows. Publishing a release attaches single-file builds for Linux, macOS and Windows.

MIT licensed.
