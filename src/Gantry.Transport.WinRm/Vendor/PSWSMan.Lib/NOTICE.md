This directory contains the PSWSMan.Lib source from PSWSMan v3.0.0,
commit 9078d53b79cb8de3e6a28de0fb30c34218d5fa55:
https://github.com/jborean93/PSWSMan/tree/v3.0.0/src/PSWSMan.Lib

Copyright Jordan Borean. See LICENSE for the MIT license.

Gantry changes: bounded, streaming WinRS Receive parsing avoids materializing
file payloads as immutable strings; response correlation is checked before
processing faults. XML readers prohibit DTDs and bound input; parser exceptions
do not include server response data. WinRS Send supports byte-based base64 encoding without
materializing file payloads as strings. The vendored codec has no network
or authentication code. Gantry uses the .NET HTTPS authentication stack.
