#!/bin/sh
# Builds consider-it-done into ~/.consider-it-done/bin, as 'consider-it-done' and 'cid'.
set -e

bin="$HOME/.consider-it-done/bin"
dotnet publish "$(dirname "$0")/src/ConsiderItDone.Cli" -c Release -o "$bin" --nologo -v q
ln -sf consider-it-done "$bin/cid"

case ":$PATH:" in
  *":$bin:"*) echo "Installed. Run: cid" ;;
  *) echo "Installed to $bin"
     echo "Add it to your PATH, for example: export PATH=\"\$PATH:$bin\"" ;;
esac
