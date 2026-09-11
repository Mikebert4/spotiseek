#!/bin/bash 

# Delete all the mp3 artifacts.
find ./* -name "*.mp3" -type f -delete

export SLSK_USER="$1"
export SLSK_PW="$2"

cd server
node index.js
