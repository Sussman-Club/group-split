#!/usr/bin/env bash
set -euo pipefail

# Validates the production inputs mapped by deploy.yml before the image build starts.

missing=0

value() {
  printf '%s' "${!1:-}"
}

require() {
  for name in "$@"; do
    if [ -z "$(value "$name")" ]; then
      echo "${name} is not set on the production environment" >&2
      missing=1
    fi
  done
}

require_when() {
  local flag="$1"
  shift
  [ "$(value "$flag")" = "true" ] || return 1
  require "$@"
}

require WEB_HOSTNAME MCP_ISSUER MCP_RESOURCE MCP_EXCHANGE_CLIENT_ID MCP_EXCHANGE_CLIENT_SECRET DASHBOARD_TOKEN DB_SERVER_PASSWORD KEYCLOAK_PASSWORD \
        KEYCLOAK_ADMIN_USER KEYCLOAK_ADMIN_PASSWORD KEYCLOAK_ACCOUNT_DELETION_SECRET CACHE_PASSWORD \
        STORAGE_ACCESSKEY STORAGE_SECRETKEY

# MCP is reached through the web host, and the deployed API uses this same Keycloak
# issuer. A mismatched value can make a release healthy but unable to authenticate.
if [ -n "$(value MCP_RESOURCE)" ] && [[ ! "$(value MCP_RESOURCE)" =~ ^https://[^/?#@]+/mcp$ ]]; then
  echo "MCP_RESOURCE must be an HTTPS origin followed by /mcp." >&2
  missing=1
fi
if [ -n "$(value WEB_HOSTNAME)" ] && [ -n "$(value MCP_RESOURCE)" ] \
   && [ "$(value MCP_RESOURCE)" != "${WEB_HOSTNAME%/}/mcp" ]; then
  echo "MCP_RESOURCE must be WEB_HOSTNAME followed by /mcp." >&2
  missing=1
fi
if [ -n "$(value WEB_HOSTNAME)" ] && [ -n "$(value MCP_ISSUER)" ] \
   && [ "$(value MCP_ISSUER)" != "${WEB_HOSTNAME%/}/idp/realms/group-split" ]; then
  echo "MCP_ISSUER must be the group-split realm issuer on WEB_HOSTNAME." >&2
  missing=1
fi

require_when SMTP_ENABLED SMTP_HOST SMTP_FROM SMTP_USER SMTP_PASSWORD \
  || echo "::notice::SMTP_ENABLED is not true. Keycloak sends no mail, and the sign-in page offers no password reset."
require_when GOOGLE_SIGN_IN_ENABLED GOOGLE_CLIENT_ID GOOGLE_CLIENT_SECRET \
  || echo "::notice::GOOGLE_SIGN_IN_ENABLED is not true. The login page offers no Google button."

# Sign-up sends a verification mail, and somebody locked out of an address a stranger
# registered gets back in through the password reset mail (#358).
case "$(value SELF_REGISTRATION_ENABLED)" in
  ""|false) echo "::notice::SELF_REGISTRATION_ENABLED is not true. Nobody can create an account on the sign-in page." ;;
  true)
    if [ "$(value SMTP_ENABLED)" != "true" ]; then
      echo "SELF_REGISTRATION_ENABLED is true but SMTP_ENABLED is not. Sign-up needs mail for the verification and the password reset." >&2
      missing=1
    fi ;;
  *)
    echo "SELF_REGISTRATION_ENABLED must be true or false, in lower case." >&2
    missing=1 ;;
esac

require_when PUSH_ENABLED PUSH_PROJECT_ID FIREBASE_SERVICE_ACCOUNT_BASE64 \
  || echo "::notice::PUSH_ENABLED is not true. Push notification sending is off."

# Plaid credentials can enable bank links even when PLAID_ENABLED is false. The API needs
# BANK_KEY_CERTIFICATE in either case so its stored access tokens remain protected.
require_when PLAID_ENABLED PLAID_CLIENT_ID PLAID_SECRET BANK_KEY_CERTIFICATE \
  || echo "::notice::PLAID_ENABLED is not true. Nobody can link a bank."

if [ "$(value PLAID_ENABLED)" != "true" ] && [ -n "$(value PLAID_CLIENT_ID)" ] \
   && [ -n "$(value PLAID_SECRET)" ] && [ -z "$(value BANK_KEY_CERTIFICATE)" ]; then
  echo "PLAID_CLIENT_ID and PLAID_SECRET are set, so the API links banks whatever PLAID_ENABLED says, but BANK_KEY_CERTIFICATE is not set on the production environment. Set it, or remove the Plaid credentials." >&2
  missing=1
fi

require_when AZURE_OPENAI_ENABLED AZURE_OPENAI_ENDPOINT AZURE_OPENAI_MODEL AZURE_OPENAI_API_KEY \
  || echo "::notice::AZURE_OPENAI_ENABLED is not true. Azure OpenAI receipt transcription is off."

[ "$missing" -eq 0 ]
