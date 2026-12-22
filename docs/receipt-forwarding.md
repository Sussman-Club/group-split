# Receipt forwarding

Each user can forward a receipt or order confirmation email to a personal address. The PDFs
and photos attached to it, or the email itself when nothing is attached, are read into that
user's receipt inbox, the same way an upload is. Nothing is filed as an expense until the
user does it.

Mail arrives through [Resend's inbound email](https://resend.com/docs/dashboard/receiving/introduction).
Forwarding is off until the domain, the webhook secret and the API key are all set. While it
is off, the receipt inbox shows no address and `POST /webhooks/email` answers 404.

## The address

An address is 16 random characters (80 bits, `a-z` and `2-7`) at the forwarding domain, for
example `k3v7q2mz5xw4hd6a@receipts.example.com`. It is made the first time the receipt inbox
asks for it (`GET /receipts/forwarding-address`) and stored in `ReceiptForwardingAddress`,
one row per user.

Anyone who knows the address can put files in that inbox, so it is the only credential. The
sender is not checked: people forward from addresses we have never seen. **Get a new
address** (`POST /receipts/forwarding-address`) replaces it, and mail to the old one is
dropped from then on. Deleting an account deletes its address.

## What happens to an email

1. Resend receives the email and calls `POST /webhooks/email` with an `email.received`
   event. The event has the recipients and a list of attachments, but no content.
2. The API checks the Svix signature (`svix-id`, `svix-timestamp`, `svix-signature`) over
   the raw body with the webhook secret. A bad signature, or a timestamp more than five
   minutes from now, is answered 401.
3. The recipients (`received_for`, `to`, `cc`, `bcc`) are matched against current addresses on
   the forwarding domain. One sent to several people's addresses reaches each of them. An
   email for no current address is answered 200 and dropped, so Resend does not retry it.
4. Each attachment named as a JPG, PNG, WebP or PDF becomes an `import-forwarded-receipt`
   background job, up to ten per email and 100 a day per person (`RateLimits:ForwardedReceipts`).
   Past that they are dropped, so one address cannot use up the readings everybody shares.
   Images marked inline that have a content id are skipped, because the body shows them:
   they are logos and tracking pixels. Jobs hold only the user, email and attachment ids.
5. The job asks Resend for the attachment's download address, downloads the file (10 MB at
   most), checks that its first bytes match its type, and imports it through
   `ReceiptImportService`. That is the upload path: duplicate checks, the reading, then an
   inbox receipt.
6. An email with no such attachment becomes one `import-forwarded-email-body` job instead.
   Online shops and marketplaces often send the order only as HTML. The job fetches the
   email (`GET /emails/receiving/{id}`), takes the text of its HTML part, or its text part
   when the HTML has no words, and prints it with the sender and subject into a plain text
   PDF of at most 600 lines. That PDF is imported like an attached file and counts toward the
   same daily limit. The layout and images of the email are not kept; the reading works from
   the words, and an emoji prints as a question mark.

Retries are safe. Each file is imported with a fingerprint made from the email and
attachment ids, or the email id for a body, so a repeated webhook or a job run twice finds
the first receipt and adds nothing. A file that is not what its name says is logged and
skipped without a retry. A failed download or Resend call is retried by the job queue.

## Setting it up

1. In Resend, add the forwarding domain and turn on receiving. Use a subdomain such as
   `receipts.example.com`, because Resend's MX record has to be the domain's lowest-priority
   MX and would take over any mail the domain already gets. Add the MX record the Resend
   dashboard shows and wait until it is verified. Any local part on the domain reaches the
   webhook, so no inbox per user is needed.
2. Add a webhook for `email.received` pointing at `{web-hostname}/webhooks/email`. Copy its
   signing secret.
3. Create an API key that can read received emails.
4. Set the variable `RECEIPT_FORWARDING_DOMAIN` and the secrets
   `RECEIPT_FORWARDING_WEBHOOK_SECRET` and `RECEIPT_FORWARDING_API_KEY` in the `production`
   environment, then deploy. Locally, the same values go in the AppHost's user secrets as
   `Parameters:receipt-forwarding-domain`, `Parameters:receipt-forwarding-webhook-secret` and
   `Parameters:receipt-forwarding-api-key`; Resend needs a public URL to reach, such as a
   tunnel.

## Retention

Resend keeps received emails on its side; check its plan for how long. GroupSplit stores
only the attachments it imports and the PDFs it prints from email bodies, as receipt files,
and they are deleted with the receipt or the account like any other upload. The webhook
body is not stored.
