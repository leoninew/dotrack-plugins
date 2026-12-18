package v1

import (
	"crypto/rand"
	"encoding/base64"
	"encoding/hex"
	"fmt"
)

const (
	HeaderAgentID   = "X-Mirror-Agent-Id"
	HeaderDeviceID  = "X-Mirror-Device-Id"
	HeaderTimestamp = "X-Mirror-Timestamp"
	HeaderSignature = "X-Mirror-Signature"

	TunnelAuthPrefix    = "dotrack-mirror-v1:tunnel-auth"
	RelayAPIPrefix      = "dotrack-mirror-v1:relay-api"
	E2EEHandshakePrefix = "dotrack-mirror-v1:e2ee-handshake"

	RelayAPIMaxSkewSeconds = 300
)

func BuildTunnelAuthMessage(agentID, deviceID, publicKeyB64, challengeID, nonce string) string {
	return fmt.Sprintf("%s\n%s\n%s\n%s\n%s\n%s",
		TunnelAuthPrefix, agentID, deviceID, publicKeyB64, challengeID, nonce)
}

func BuildRelayAPIMessage(method, path, agentID, deviceID, timestamp string) string {
	return fmt.Sprintf("%s\n%s\n%s\n%s\n%s\n%s",
		RelayAPIPrefix, method, path, agentID, deviceID, timestamp)
}

func BuildE2EEHandshakeMessage(
	requestID, agentID, agentDeviceID, clientEphemeralPubB64, agentEphemeralPubB64 string,
) string {
	return fmt.Sprintf("%s\n%s\n%s\n%s\n%s\n%s",
		E2EEHandshakePrefix, requestID, agentID, agentDeviceID, clientEphemeralPubB64, agentEphemeralPubB64)
}

// NewTunnelChallenge generates a unique challengeId (tchl_<24hex>) and a 32-byte
// base64url-encoded nonce (43 chars) for /tunnel/v1 Ed25519 handshakes.
func NewTunnelChallenge() (challengeID, nonce string, err error) {
	var idRaw [12]byte
	if _, err := rand.Read(idRaw[:]); err != nil {
		return "", "", fmt.Errorf("protocol v1: generate tunnel challengeId: %w", err)
	}
	var nonceRaw [32]byte
	if _, err := rand.Read(nonceRaw[:]); err != nil {
		return "", "", fmt.Errorf("protocol v1: generate tunnel nonce: %w", err)
	}
	return "tchl_" + hex.EncodeToString(idRaw[:]),
		base64.RawURLEncoding.EncodeToString(nonceRaw[:]),
		nil
}
