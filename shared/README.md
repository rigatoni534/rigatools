# shared/

This folder holds the contract between the desktop app and every client. It holds documentation only, no code and no build.

| File | Purpose |
| --- | --- |
| `protocol.md` | The wire protocol for the port 6767 server, version 1. Message types, field names, samples and security rules. |
| `protocol.schema.json` | JSON Schema for the same messages. Use it to check that a message is valid. |

Rules for this folder:

1. Only put material here that both the desktop app and the Android app must obey.
2. Change the protocol version when you make a message incompatible with old clients.
3. Put app code in `desktop/` or `android/`, never here.
