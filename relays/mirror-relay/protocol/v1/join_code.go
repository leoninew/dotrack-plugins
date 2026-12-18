package v1

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/base64"
	"errors"
	"fmt"
	"strings"
	"unicode"
)

const (
	JoinCodeDomainPrefix = "dotrack-mirror-v1:join-proof"
	JoinCodeAlphabet     = "ABCDEFGHJKMNPQRSTVWXYZ23456789"
	JoinCodeLength       = 8
	MaxJoinProofLength   = 128

	JoinCodeDefaultTTLSeconds = 300
	JoinCodeMinTTLSeconds     = 30
	JoinCodeMaxTTLSeconds     = 3600
	JoinCodeDefaultMaxUses    = 1
	JoinCodeMaxUsesLimit      = 20
	JoinCodeMaxFailedAttempts = 5
)

var ErrInvalidJoinCode = errors.New("protocol v1: invalid join code")

// NormalizeJoinCode strips hyphens and whitespace, converts to uppercase,
// and strictly validates length == JoinCodeLength with all characters in JoinCodeAlphabet.
func NormalizeJoinCode(raw string) (string, error) {
	var b strings.Builder
	b.Grow(JoinCodeLength)
	for _, r := range raw {
		if r == '-' || unicode.IsSpace(r) {
			continue
		}
		upper := unicode.ToUpper(r)
		if upper > 127 || !strings.ContainsRune(JoinCodeAlphabet, upper) {
			return "", ErrInvalidJoinCode
		}
		b.WriteRune(upper)
		if b.Len() > JoinCodeLength {
			return "", ErrInvalidJoinCode
		}
	}
	if b.Len() != JoinCodeLength {
		return "", ErrInvalidJoinCode
	}
	return b.String(), nil
}

// BuildJoinProofMessage builds the domain-separated canonical HMAC-SHA256 input
// for one-time join-code proof authentication.
func BuildJoinProofMessage(agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt string) string {
	return fmt.Sprintf("%s\n%s\n%s\n%s\n%s",
		JoinCodeDomainPrefix, agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt)
}

// ComputeJoinProof computes base64url_nopad(HMAC-SHA256(key=UTF8(normalizedJoinCode), msg=canonical)).
func ComputeJoinProof(joinCode, agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt string) (string, error) {
	normalized, err := NormalizeJoinCode(joinCode)
	if err != nil {
		return "", err
	}
	mac := hmac.New(sha256.New, []byte(normalized))
	mac.Write([]byte(BuildJoinProofMessage(agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt)))
	return base64.RawURLEncoding.EncodeToString(mac.Sum(nil)), nil
}

// VerifyJoinProof verifies a base64url-encoded joinProof in constant time using hmac.Equal.
func VerifyJoinProof(joinCode, agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt, proofB64 string) bool {
	if proofB64 == "" || len(proofB64) > MaxJoinProofLength || strings.TrimSpace(proofB64) != proofB64 {
		return false
	}
	got, err := base64.RawURLEncoding.DecodeString(proofB64)
	if err != nil || len(got) != sha256.Size {
		return false
	}
	normalized, err := NormalizeJoinCode(joinCode)
	if err != nil {
		return false
	}
	mac := hmac.New(sha256.New, []byte(normalized))
	mac.Write([]byte(BuildJoinProofMessage(agentID, clientDeviceID, clientPublicKey, clientProofIssuedAt)))
	expected := mac.Sum(nil)
	return hmac.Equal(got, expected)
}
