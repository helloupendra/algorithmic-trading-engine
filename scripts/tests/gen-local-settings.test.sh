#!/usr/bin/env bash
# The Dhan section of the generated appsettings.Local.json (scripts/_gen_local_settings.py):
# every deploy rewrites that file, so what it leaves out, every restarted API lacks.
# Run: bash scripts/tests/gen-local-settings.test.sh
set -uo pipefail
cd "$(dirname "$0")/../.." || exit 1

FAILS=0
check() {  # description, expected, actual
  if [ "$2" = "$3" ]; then echo "  ok   $1"; else echo "  FAIL $1 (expected $2, got $3)"; FAILS=$((FAILS + 1)); fi
}

dhan() {  # key=value ... -> the Dhan section as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env).get("Dhan"), sort_keys=True))
PY
}

echo "Dhan section"
check "client id, key and secret are written" \
  '{"ApiKey": "k", "ApiSecret": "s", "ClientId": "1100"}' \
  "$(dhan DHAN_CLIENT_ID=1100 DHAN_API_KEY=k DHAN_API_SECRET=s)"
check "a pasted access token is never written" \
  '{"ClientId": "1100"}' \
  "$(dhan DHAN_CLIENT_ID=1100 DHAN_ACCESS_TOKEN=eyJdead)"
check "unset keys are left out, not written empty (they would hide the env fallback)" \
  '{}' \
  "$(dhan DHAN_CLIENT_ID= DHAN_PIN=)"
check "PIN and TOTP secret reach the automatic sign-in" \
  '{"ClientId": "1100", "Pin": "123456", "TotpSecret": "ABCD"}' \
  "$(dhan DHAN_CLIENT_ID=1100 DHAN_PIN=123456 DHAN_TOTP_SECRET=ABCD)"
check "the chain poller switch is a boolean" \
  '{"ChainPoller": {"Enabled": true}}' \
  "$(dhan DHAN_CHAIN_POLLER_ENABLED=True)"
check "anything else for the switch is ignored" \
  '{}' \
  "$(dhan DHAN_CHAIN_POLLER_ENABLED=yes)"
check "the closing-auction recorder's switch is a boolean" \
  '{"Cas": {"Enabled": true}}' \
  "$(dhan DHAN_CAS_ENABLED=true)"
check "and is left out when unset" \
  '{}' \
  "$(dhan DHAN_CAS_ENABLED=)"
check "the depth recorder's switch is a boolean" \
  '{"Depth200": {"Enabled": true}}' \
  "$(dhan DHAN_DEPTH200_ENABLED=TRUE)"
check "anything but true or false leaves it out" \
  '{}' \
  "$(dhan DHAN_DEPTH200_ENABLED=on)"
check "the footprint trades recorder's switch is a boolean" \
  '{"Trades": {"Enabled": true}}' \
  "$(dhan DHAN_TRADES_ENABLED=True)"
check "and false is kept, so appsettings can turn it off" \
  '{"Trades": {"Enabled": false}}' \
  "$(dhan DHAN_TRADES_ENABLED=false)"
check "and anything but true or false leaves it out" \
  '{}' \
  "$(dhan DHAN_TRADES_ENABLED=1)"
check "the US stocks recorder's switch is a boolean" \
  '{"Global": {"Enabled": true}}' \
  "$(dhan DHAN_GLOBAL_ENABLED=true)"
check "and false is kept, unset left out" \
  '{"Global": {"Enabled": false}}' \
  "$(dhan DHAN_GLOBAL_ENABLED=False)"
check "the news and movers switches are booleans of their own" \
  '{"Movers": {"Enabled": false}, "News": {"Enabled": true}}' \
  "$(dhan DHAN_NEWS_ENABLED=true DHAN_MOVERS_ENABLED=False)"
check "the stock option chains' switch is a boolean" \
  '{"StockChains": {"Enabled": true}}' \
  "$(dhan DHAN_STOCK_CHAINS_ENABLED=true)"
check "and is left out when unset or unreadable" \
  '{}' \
  "$(dhan DHAN_STOCK_CHAINS_ENABLED= DHAN_STOCK_CHAINS_ENABLED=on)"
check "so are the technical cross-check and the company info snapshot" \
  '{"CompanyInfo": {"Enabled": true}, "Technical": {"Enabled": true}}' \
  "$(dhan DHAN_TECHNICAL_ENABLED=true DHAN_COMPANY_INFO_ENABLED=TRUE)"
check "and the evening's index option import" \
  '{"OptionHistoryDaily": {"Enabled": true}}' \
  "$(dhan DHAN_OPTION_HISTORY_DAILY_ENABLED=true)"
check "and the stock backfill with its daily share" \
  '{"StockBackfill": {"Enabled": true, "RequestsPerDay": 75000}}' \
  "$(dhan DHAN_STOCK_BACKFILL_ENABLED=true DHAN_STOCK_BACKFILL_REQUESTS_PER_DAY=75000)"
check "a share that is not a positive number is left out" \
  '{"StockBackfill": {"Enabled": false}}' \
  "$(dhan DHAN_STOCK_BACKFILL_ENABLED=False DHAN_STOCK_BACKFILL_REQUESTS_PER_DAY=lots)"

echo "Portfolio section"
portfolio() {  # key=value ... -> the Portfolio section as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env).get("Portfolio"), sort_keys=True))
PY
}
check "nothing set writes nothing (the page falls back to the platform's apps)" '{}' "$(portfolio PORTFOLIO_FYERS_APP_ID=)"
check "the FYERS app and the Angel key are written" \
  '{"Angel": {"ApiKey": "ak"}, "Fyers": {"AppId": "A-100", "RedirectUri": "https://x/api/Portfolio/callback/fyers", "SecretKey": "s"}}' \
  "$(portfolio PORTFOLIO_FYERS_APP_ID=A-100 PORTFOLIO_FYERS_SECRET_KEY=s PORTFOLIO_FYERS_REDIRECT_URI=https://x/api/Portfolio/callback/fyers PORTFOLIO_ANGEL_API_KEY=ak)"

echo "Telegram section"
telegram() {  # key=value ... -> the Telegram section's chat ids
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
t = build_api_settings(env)["Telegram"]
print(t["ChatId"], t["SystemChatId"] or "-")
PY
}
check "the system chat is carried to the API"  "-100111 -100222" "$(telegram TELEGRAM_CHAT_ID=-100111 TELEGRAM_SYSTEM_CHAT_ID=-100222)"
check "and is empty when .env has none"        "-100111 -"       "$(telegram TELEGRAM_CHAT_ID=-100111)"

echo "Ai section"
ai() {  # key=value ... -> the Ai section's key and base URL
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
a = build_api_settings(env)["Ai"]
print(a["ApiKey"] or "-", a["BaseUrl"])
PY
}
check "the NVIDIA key reaches the API"            "nvapi-x https://integrate.api.nvidia.com/v1" "$(ai NVIDIA_API_KEY=nvapi-x)"
check "no key is written empty, with the default endpoint" "- https://integrate.api.nvidia.com/v1" "$(ai)"
check "the endpoint can be moved"                 "- http://localhost:8000/v1"                  "$(ai NVIDIA_API_BASE_URL=http://localhost:8000/v1)"

bedrock() {  # key=value ... -> the Ai section's Bedrock part as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env)["Ai"].get("Bedrock"), sort_keys=True))
PY
}
check "Bedrock is left out unless switched on (off in code)"  "null"                                        "$(bedrock)"
check "the switch and the region reach the API"     '{"Enabled": true, "Region": "us-east-1"}'    "$(bedrock AI_BEDROCK_ENABLED=true AI_BEDROCK_REGION=us-east-1)"
check "anything else for the switch is ignored"     "null"                                        "$(bedrock AI_BEDROCK_ENABLED=yes)"
check "no AWS credential is ever carried"           "null"                                        "$(bedrock AWS_ACCESS_KEY_ID=not-a-key AWS_SECRET_ACCESS_KEY=not-a-secret)"

bedrock_open() {  # key=value ... -> the Ai section's BedrockOpen part as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env)["Ai"].get("BedrockOpen"), sort_keys=True))
PY
}
check "the open models are left out unless set (on in code)" "null"               "$(bedrock_open)"
check "they can be switched off"                    '{"Enabled": false}'                          "$(bedrock_open AI_BEDROCK_OPEN_ENABLED=false)"
check "and on, whatever the case"                   '{"Enabled": true}'                           "$(bedrock_open AI_BEDROCK_OPEN_ENABLED=True)"
check "anything else for their switch is ignored"   "null"                                        "$(bedrock_open AI_BEDROCK_OPEN_ENABLED=no)"
check "no AWS credential or token is carried"       "null"                                        "$(bedrock_open AWS_BEARER_TOKEN_BEDROCK=not-a-token AWS_SECRET_ACCESS_KEY=not-a-secret)"

claude_code() {  # key=value ... -> the Ai section's ClaudeCode part as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env)["Ai"].get("ClaudeCode"), sort_keys=True))
PY
}
check "Claude Code is left out unless switched on (off in code)" "null"            "$(claude_code)"
check "it is switched on, whatever the case"        '{"Enabled": true}'                           "$(claude_code AI_CLAUDE_CODE_ENABLED=TRUE)"
check "false and anything else leave it out"        "null"                                        "$(claude_code AI_CLAUDE_CODE_ENABLED=yes)"
check "its sign-in token is never carried"          '{"Enabled": true}'                           "$(claude_code AI_CLAUDE_CODE_ENABLED=true CLAUDE_CODE_OAUTH_TOKEN=not-a-token)"

voice() {  # key=value ... -> the Ai section's Voice part as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env)["Ai"].get("Voice"), sort_keys=True))
PY
}
check "voice is left out unless set (on in code)"   "null"                                        "$(voice)"
check "voice notes can be switched off"             '{"Enabled": false}'                          "$(voice AI_VOICE_ENABLED=false)"
check "spoken replies alone can be switched off"    '{"SpeakReplies": false}'                     "$(voice AI_VOICE_SPEAK_REPLIES=False)"
check "both together"                               '{"Enabled": true, "SpeakReplies": false}'    "$(voice AI_VOICE_ENABLED=true AI_VOICE_SPEAK_REPLIES=false)"
check "anything else for a switch is ignored"       "null"                                        "$(voice AI_VOICE_ENABLED=on AI_VOICE_SPEAK_REPLIES=1)"
check "voxtral can be put back as the speech-to-text" '{"TranscribeProvider": "voxtral"}'          "$(voice AI_VOICE_TRANSCRIBE_PROVIDER=Voxtral)"
check "an unknown speech-to-text is left out"       "null"                                        "$(voice AI_VOICE_TRANSCRIBE_PROVIDER=whisper)"
check "no AWS credential is carried"                "null"                                        "$(voice AWS_ACCESS_KEY_ID=not-a-key AWS_SECRET_ACCESS_KEY=not-a-secret)"

actions() {  # key=value ... -> the Ai section's Actions part as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env)["Ai"].get("Actions"), sort_keys=True))
PY
}
check "actions are left out unless set (on in code)" "null"                                       "$(actions)"
check "Ira's actions can be switched off"           '{"Enabled": false}'                          "$(actions AI_ACTIONS_ENABLED=false)"
check "and on, whatever the case"                   '{"Enabled": true}'                           "$(actions AI_ACTIONS_ENABLED=TRUE)"
check "anything else for the switch is ignored"     "null"                                        "$(actions AI_ACTIONS_ENABLED=yes)"

upstox() {  # key=value ... -> the Upstox section as sorted JSON
  python3 - "$@" <<'PY'
import json, sys
sys.path.insert(0, "scripts")
from _gen_local_settings import build_api_settings
env = dict(arg.split("=", 1) for arg in sys.argv[1:])
print(json.dumps(build_api_settings(env).get("Upstox"), sort_keys=True))
PY
}

echo "Upstox section"
check "key, secret, redirect and user are written"  '{"ApiKey": "k", "ApiSecret": "s", "RedirectUri": "https://x/api/upstox/callback", "UserId": "AB1234"}' \
  "$(upstox UPSTOX_API_KEY=k UPSTOX_API_SECRET=s UPSTOX_REDIRECT_URI=https://x/api/upstox/callback UPSTOX_USER_ID=AB1234)"
check "unset keys are left out, not written empty"  '{}'                                          "$(upstox UPSTOX_API_KEY= UPSTOX_USER_ID=)"
check "no token is ever written"                    '{"ApiKey": "k"}'                             "$(upstox UPSTOX_API_KEY=k UPSTOX_ACCESS_TOKEN=eyJdead)"
check "orders are left out unless set (off in code)" '{}'                                         "$(upstox UPSTOX_ORDERS_ENABLED=yes UPSTOX_ORDER_MAX_LOTS=two)"
check "orders can be switched on, with their rules"  '{"Orders": {"AlgoName": "a", "Enabled": true, "MaxLots": 2, "Product": "I"}}' \
  "$(upstox UPSTOX_ORDERS_ENABLED=True UPSTOX_ORDER_PRODUCT=i UPSTOX_ORDER_MAX_LOTS=2 UPSTOX_ALGO_NAME=a)"

[ "$FAILS" -eq 0 ] && echo "all passed" || { echo "$FAILS failed"; exit 1; }
