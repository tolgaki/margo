#!/bin/sh
# Choose which Work IQ capabilities a Margo Cloud deployment shows. Run from cloud/, then provision and redeploy:
#
#   sh scripts/profile.sh standard    # the default: listening and her own actions off
#   sh scripts/profile.sh showcase    # every capability on, for a demo or test tenant
#   sh scripts/profile.sh             # print the current settings
#
# A profile is only these azd environment values; set any of them yourself afterwards to mix.
#
#   MARGO_LISTEN                  Margo reads the group chats, meeting chats and channels she is in. Their members
#                                 are not told.
#   MARGO_OWN_ACTIONS             In her manager's one-to-one chat she uses Work IQ's write tools on her own account
#                                 without a card. What she reads in that turn can try to steer what she sends.
#   MARGO_INSTANCE_MIN_REPLICAS   1 keeps each instance's container running, which listening needs (and which costs
#                                 a container per hired Margo around the clock).
set -eu

show() {
  values=$(azd env get-values 2>/dev/null || true)
  for name in MARGO_LISTEN MARGO_OWN_ACTIONS MARGO_INSTANCE_MIN_REPLICAS; do
    value=$(printf '%s\n' "$values" | sed -n "s/^$name=\"\{0,1\}\([^\"]*\)\"\{0,1\}$/\1/p")
    printf '%s=%s\n' "$name" "${value:-(default)}"
  done
}

case "${1:-}" in
  "")
    show
    exit 0
    ;;
  standard) listen=off; own=off; replicas=0 ;;
  showcase) listen=on; own=on; replicas=1 ;;
  *)
    printf 'usage: sh scripts/profile.sh [standard|showcase]\n' >&2
    exit 2
    ;;
esac

azd env set MARGO_LISTEN "$listen" >/dev/null
azd env set MARGO_OWN_ACTIONS "$own" >/dev/null
azd env set MARGO_INSTANCE_MIN_REPLICAS "$replicas" >/dev/null
printf '==> profile %s:\n' "$1"
show
if [ "$1" = showcase ]; then
  printf '%s\n' "==> Showcase: tell the people in Margo's chats and channels that she reads them, and her manager that she" \
                "    sends from her own account without a card (docs/safety.md, 'what needs a card')."
fi
printf '%s\n' "==> Apply it: azd provision, then sh scripts/provisioner.sh redeploy-all"
