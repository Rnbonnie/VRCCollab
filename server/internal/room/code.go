package room

import (
	"crypto/rand"
	"encoding/hex"
)

const alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"

func roomCode() string {
	var b [6]byte
	rand.Read(b[:])
	for i, v := range b {
		// The 32-character alphabet divides the byte range evenly.
		b[i] = alphabet[int(v)%len(alphabet)]
	}
	return "VRC-" + string(b[:4]) + "-" + string(b[4:])
}

func randomID(prefix string, size int) string {
	b := make([]byte, size)
	rand.Read(b)
	return prefix + hex.EncodeToString(b)
}
