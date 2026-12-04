# Privacy — Lumi

_Last updated: December 2026_

Lumi is a desktop app. It has no servers, no accounts and no analytics.

## What stays on your PC
- Your library, playlists, favourites, settings and a short listening history (used only to build the "Per te" home) are saved in `%LOCALAPPDATA%\Lumi` on your computer.
- Lumi never uploads them anywhere. You can export or delete them at any time (deleting that folder resets Lumi).

## What Lumi sends over the internet
- **YouTube**: search queries, requests for public song pages (to show related songs and recommendations) and the official embedded player, which plays the music. These requests go directly from your PC to YouTube/Google and are governed by [Google's Privacy Policy](https://policies.google.com/privacy).
- **Sign-in (optional)**: if you choose "Sign in to YouTube", you sign in on Google's own page inside Lumi. Lumi never sees or stores your password.
- **Soundroom (Supporter)**: a room code contains only the list of song IDs and a start time. It is shared only by you, the way you choose (copy & paste). There is no Lumi server.

## What Lumi does not do
- No telemetry, crash reporting, tracking or advertising IDs.
- No downloading or saving of audio or video.

## Contact
Open an issue at https://github.com/mcernu/lumi/issues
