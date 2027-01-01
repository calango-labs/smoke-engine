---
applyTo: "src/Smoke.Networking/**"
---

Treat every received byte as untrusted. Check lengths before reading, never size an allocation from the wire and drop malformed datagrams without throwing. Keep no state for an address before it answers the challenge, and never reply to it with more bytes than it sent. Check sequence wraparound, window and queue bounds, datagram size, and allocations on steady-state send and receive. The transport starts no threads and never blocks. No engine assembly may use it in code.

Keep one code path: every connection is encrypted and there is no plaintext mode. Use only `System.Security.Cryptography` primitives and invent no cryptography. Never seal two plaintexts with one key and nonce, change nothing on a datagram that fails authentication and do public key work only after the cookie, within the per-update bound. A change to the handshake, key schedule, token or datagram layout updates the protocol section of docs/networking.md and gets a tampering test.
