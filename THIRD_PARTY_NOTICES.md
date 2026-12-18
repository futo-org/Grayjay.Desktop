# Third-party notices

## airkast

Aspects of the AirPlay protocol implementation in this repository — including pairing and
session control, NTP timing, HTTP Digest authentication, HLS rendition numbering, and play-queue
handling — were informed by or adapted from **airkast**:

- Project: https://github.com/aivanyuk/airkast
- Copyright 2026 Artem Ivaniuk
- License: Apache License 2.0 (see [`ThirdParty/airkast-LICENSE.txt`](ThirdParty/airkast-LICENSE.txt) and [`ThirdParty/airkast-NOTICE.txt`](ThirdParty/airkast-NOTICE.txt))

Changes: reimplemented in C#/.NET for Grayjay Desktop and integrated with Grayjay's casting,
media-preparation, and UI layers.

Protocol details were also cross-checked against the MIT-licensed **pyatv** and **dart_cast**
projects; no source code from those projects is included here.

## Apple AirPlay trademark

AirPlay is a trademark of Apple Inc., registered in the U.S. and other countries. This project is
an independent implementation and is not affiliated with, endorsed by, or sponsored by Apple Inc.
