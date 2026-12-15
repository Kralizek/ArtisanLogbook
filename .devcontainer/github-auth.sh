#!/usr/bin/env bash
set -eu

token_file=".devcontainer/.gh-token"
trap 'rm -f -- "$token_file"' EXIT

if [ ! -s "$token_file" ]; then
  echo "GitHub authentication token is missing; sign in with gh on the host." >&2
  exit 1
fi

env -u GH_TOKEN -u GITHUB_TOKEN gh auth login --hostname github.com --with-token < "$token_file"
