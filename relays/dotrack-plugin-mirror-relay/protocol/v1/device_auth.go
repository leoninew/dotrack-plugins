package v1

import (
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"errors"
	"fmt"
	"strings"
)

const (
	ClaimSecretHeader = "X-Mirror-Claim-Secret"
	KeyAlgorithmEd25519 = "ed25519"

	DefaultPairingTTLSeconds      = 120
	MaxPairingTTLSeconds          = 180
	ClaimMemoryTTLSeconds         = 60
	ChallengeTTLSeconds           = 30
	DeviceTokenTTLSeconds         = 600
	ProofMaxSkewSeconds           = 300
	SelfRevokeMaxSkewSeconds      = 300
	SelfRevokeDomainPrefix        = "dotrack-mirror-v1:self-revoke"
	DefaultPairRateLimitPerMinute = 10
	DefaultPairMaxPendingPerAgent = 5
	MaxGlobalPairings             = 256
)

type PairingStatus string

const (
	PairingPending  PairingStatus = "pending"
	PairingApproved PairingStatus = "approved"
	PairingRejected PairingStatus = "rejected"
	PairingExpired  PairingStatus = "expired"
	PairingOffline  PairingStatus = "offline"
)

type CreatePairingRequest struct {
	AgentID             string `json:"agentId"`
	DeviceLabel         string `json:"deviceLabel,omitempty"`
	ClientDeviceID      string `json:"clientDeviceId"`
	ClientKeyAlgorithm  string `json:"clientKeyAlgorithm"`
	ClientPublicKey     string `json:"clientPublicKey"`
	ClientProof         string `json:"clientProof"`
	ClientProofIssuedAt string `json:"clientProofIssuedAt"`
	JoinProof           string `json:"joinProof,omitempty"`
}

type CreatePairingResponse struct {
	RequestID   string        `json:"requestId"`
	AgentID     string        `json:"agentId"`
	ConfirmCode string        `json:"confirmCode"`
	ClaimSecret string        `json:"claimSecret"`
	Status      PairingStatus `json:"status"`
	ExpiresAt   string        `json:"expiresAt"`
}

type PairingStatusResponse struct {
	RequestID        string        `json:"requestId"`
	AgentID          string        `json:"agentId"`
	ConfirmCode      string        `json:"confirmCode"`
	Status           PairingStatus `json:"status"`
	GrantID          string        `json:"grantId,omitempty"`
	AgentDeviceID    string        `json:"agentDeviceId,omitempty"`
	AgentPublicKey   string        `json:"agentPublicKey,omitempty"`
	AgentFingerprint string        `json:"agentFingerprint,omitempty"`
	Reason           string        `json:"reason,omitempty"`
	ExpiresAt        string        `json:"expiresAt"`
}

type DeviceAuthChallengeRequest struct {
	AgentID        string `json:"agentId"`
	ClientDeviceID string `json:"clientDeviceId"`
}

type DeviceAuthChallengeResponse struct {
	ChallengeID string `json:"challengeId"`
	Nonce       string `json:"nonce"`
	AgentID     string `json:"agentId"`
	ExpiresAt   string `json:"expiresAt"`
}

type DeviceAuthExchangeRequest struct {
	AgentID        string `json:"agentId"`
	ChallengeID    string `json:"challengeId"`
	ClientDeviceID string `json:"clientDeviceId"`
	Signature      string `json:"signature"`
}

type DeviceAuthExchangeResponse struct {
	Status      string `json:"status"`
	AgentID     string `json:"agentId"`
	GrantID     string `json:"grantId"`
	DeviceToken string `json:"deviceToken"`
	ExpiresAt   string `json:"expiresAt"`
}

type SelfRevokeRequest struct {
	AgentID        string `json:"agentId"`
	ClientDeviceID string `json:"clientDeviceId"`
	GrantID        string `json:"grantId"`
	Timestamp      string `json:"timestamp"`
	Signature      string `json:"signature"`
}

type SelfRevokeResponse struct {
	OK             bool   `json:"ok"`
	Revoked        bool   `json:"revoked"`
	AlreadyRevoked bool   `json:"alreadyRevoked"`
	GrantID        string `json:"grantId"`
}

func IsValidGrantID(id string) bool {
	return len(id) > len("grt_") && len(id) <= 128 && strings.HasPrefix(id, "grt_") && !strings.ContainsAny(id, " \t\r\n")
}

var (
	ErrInvalidEd25519Key       = errors.New("protocol v1: invalid ed25519 public key")
	ErrInvalidEd25519Signature = errors.New("protocol v1: invalid ed25519 signature")
)

func DecodeEd25519PublicKey(b64 string) (ed25519.PublicKey, error) {
	if strings.TrimSpace(b64) != b64 || b64 == "" {
		return nil, ErrInvalidEd25519Key
	}
	raw, err := base64.RawURLEncoding.DecodeString(b64)
	if err != nil || len(raw) != ed25519.PublicKeySize {
		return nil, ErrInvalidEd25519Key
	}
	return ed25519.PublicKey(raw), nil
}

func PublicKeyFingerprint(pubKey []byte) string {
	digest := sha256.Sum256(pubKey)
	return hex.EncodeToString(digest[:8])
}

func BuildPairProofMessage(agentID, clientDeviceID, algorithm, publicKeyB64, issuedAt string) string {
	return fmt.Sprintf("dotrack-mirror-v1:pair-proof\n%s\n%s\n%s\n%s\n%s",
		agentID, clientDeviceID, algorithm, publicKeyB64, issuedAt)
}

func BuildDeviceAuthMessage(agentID, clientDeviceID, challengeID, nonce string) string {
	return fmt.Sprintf("dotrack-mirror-v1:device-auth\n%s\n%s\n%s\n%s",
		agentID, clientDeviceID, challengeID, nonce)
}

func BuildSelfRevokeMessage(agentID, clientDeviceID, grantID, timestamp string) string {
	return fmt.Sprintf("%s\n%s\n%s\n%s\n%s",
		SelfRevokeDomainPrefix, agentID, clientDeviceID, grantID, timestamp)
}

func VerifyEd25519Signature(pubKey ed25519.PublicKey, message, sigB64 string) bool {
	if len(pubKey) != ed25519.PublicKeySize || strings.TrimSpace(sigB64) != sigB64 || sigB64 == "" {
		return false
	}
	sig, err := base64.RawURLEncoding.DecodeString(sigB64)
	if err != nil || len(sig) != ed25519.SignatureSize {
		return false
	}
	return ed25519.Verify(pubKey, []byte(message), sig)
}

func NewRPCRequestID() string {
	var raw [8]byte
	_, _ = rand.Read(raw[:])
	return "rpc_" + hex.EncodeToString(raw[:])
}
