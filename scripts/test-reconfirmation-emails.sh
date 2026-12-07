#!/usr/bin/env bash
# Usage: bash scripts/test-reconfirmation-emails.sh [parent-output-directory]
# Requires .NET 10, Python 3, and a running container runtime.
# Aspire-backed tests start and dispose their own stack; no existing data or inbox is cleared.
set -euo pipefail

repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

for tool in dotnet python3; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        printf 'Required tool not found: %s\n' "$tool" >&2
        exit 1
    fi
done

output_parent="${1:-$repo_root/artifacts/reconfirmation-emails}"
mkdir -p "$output_parent"
output_parent="$(cd -- "$output_parent" && pwd)"
export ADMITTO_EMAIL_PREVIEW_DIRECTORY
ADMITTO_EMAIL_PREVIEW_DIRECTORY="$(mktemp -d "$output_parent/run-$(date +%Y%m%d-%H%M%S)-XXXXXX")"
printf 'Saving email previews to %s\n' "$ADMITTO_EMAIL_PREVIEW_DIRECTORY"

dotnet test --project tests/Admitto.Core.ArchTests/Admitto.Core.ArchTests.csproj

dotnet test --project tests/Admitto.Core.IntegrationTests/Admitto.Core.IntegrationTests.csproj -- \
    --filter 'FullyQualifiedName~Execute_LimitedTickets_WarnsAndMarksOnlyFinalReminder|FullyQualifiedName~Execute_FinalReminderNearCampaignClose_OmitsResponseDeadline|FullyQualifiedName~Execute_UnlimitedTickets_OmitsCancellationWarningAndWaitlistSection|FullyQualifiedName~Execute_MixedTicketsAndWaitlists_ExplainsThatReconfirmingDoesNotGuaranteeAPlace'

# This starts the full Aspire stack and usually takes a few minutes.
dotnet test --project tests/Admitto.Api.Tests/Admitto.Api.Tests.csproj -- \
    --filter 'FullyQualifiedName~ReconfirmationEmailsTests'

python3 - "$ADMITTO_EMAIL_PREVIEW_DIRECTORY" <<'PY'
import html
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
captures = [json.loads(path.read_text()) for path in sorted(directory.glob("*.json"))]
if len(captures) != 9:
    raise SystemExit(f"Expected 9 email previews, found {len(captures)} in {directory}")

cards = []
for capture in captures:
    escape = html.escape
    cards.append(f"""<section>
<h2>{escape(capture['scenario'])}</h2>
<p><strong>Subject:</strong> {escape(capture['subject'])}</p>
<p>{escape(capture['source'])}</p>
<p><a href="{escape(capture['html'])}" target="_blank">Open original HTML</a> · <a href="{escape(capture['text'])}" target="_blank">Plain text</a></p>
<iframe title="{escape(capture['scenario'])}" src="{escape(capture['html'])}" sandbox></iframe>
</section>""")

(directory / "index.html").write_text("""<!doctype html>
<html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Reconfirmation email review</title>
<style>
body { margin: 32px auto; padding: 0 20px; max-width: 1000px; font-family: system-ui, sans-serif; background: #f1f5f9; color: #0f172a; }
section { margin: 28px 0; padding: 20px; border: 1px solid #cbd5e1; border-radius: 8px; background: white; }
iframe { width: 100%; height: 780px; border: 1px solid #e2e8f0; background: white; }
h2 { font-size: 18px; } a { color: #2563eb; }
</style>
<h1>Reconfirmation email review</h1>
<p>All assertions passed. Inspect subjects, warning emphasis, ticket/waitlist separation, and plain-text equivalents.</p>
<p>Eight captures use real built-in templates with fake SMTP; one is captured from the real Worker through MailDev.</p>
<p>The test stack has been disposed. These links contain disposable test registration IDs, so action links are not usable now. No external emails were sent.</p>
""" + "\n".join(cards) + "\n</html>\n")
print(f"Review: {(directory / 'index.html').as_uri()}")
PY

printf '\nAll checks passed. Open %s/index.html\n' "$ADMITTO_EMAIL_PREVIEW_DIRECTORY"
if [[ "$(uname -s)" == Darwin ]]; then
    open "$ADMITTO_EMAIL_PREVIEW_DIRECTORY/index.html" || printf 'Could not open a browser; use the path above.\n' >&2
fi
