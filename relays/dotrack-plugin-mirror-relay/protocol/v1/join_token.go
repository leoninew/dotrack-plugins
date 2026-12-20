package v1

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"regexp"
	"strings"
)

const (
	JoinTokenPrefix             = "dmj1_"
	JoinTokenVersion            = 1
	MaxJoinTokenLength          = 1024
	UpDefaultJoinCodeTtlSeconds = 900
)

var (
	ErrInvalidJoinToken       = errors.New("protocol v1: invalid join token")
	joinTokenFingerprintRegex = regexp.MustCompile(`^[0-9a-f]{16}$`)
)

// JoinTokenPayload represents the self-contained dmj1_ join token JSON payload
// defined in mirror-v1 SPEC.md section 13.
type JoinTokenPayload struct {
	V int    `json:"v"`
	R string `json:"r"`
	A string `json:"a"`
	C string `json:"c"`
	F string `json:"f,omitempty"`
}

func validateAndNormalizeJoinTokenPayload(p JoinTokenPayload) (JoinTokenPayload, error) {
	if p.V != JoinTokenVersion {
		return JoinTokenPayload{}, fmt.Errorf("%w: unsupported version %d", ErrInvalidJoinToken, p.V)
	}

	relayURL := strings.TrimRight(strings.TrimSpace(p.R), "/")
	if relayURL == "" {
		return JoinTokenPayload{}, fmt.Errorf("%w: empty relay URL", ErrInvalidJoinToken)
	}
	parsed, err := url.Parse(relayURL)
	if err != nil || parsed.Host == "" || parsed.User != nil || parsed.RawQuery != "" || parsed.Fragment != "" {
		return JoinTokenPayload{}, fmt.Errorf("%w: invalid relay URL %q", ErrInvalidJoinToken, p.R)
	}
	scheme := strings.ToLower(parsed.Scheme)
	if scheme != "http" && scheme != "https" {
		return JoinTokenPayload{}, fmt.Errorf("%w: unsupported relay URL scheme %q", ErrInvalidJoinToken, parsed.Scheme)
	}
	// Normalize scheme to lowercase while preserving host and optional path (without trailing slash).
	if parsed.Scheme != scheme {
		relayURL = scheme + relayURL[len(parsed.Scheme):]
	}

	agentID := strings.TrimSpace(p.A)
	if !IsValidAgentID(agentID) {
		return JoinTokenPayload{}, fmt.Errorf("%w: invalid agentId %q", ErrInvalidJoinToken, p.A)
	}

	normCode, err := NormalizeJoinCode(p.C)
	if err != nil {
		return JoinTokenPayload{}, fmt.Errorf("%w: %v", ErrInvalidJoinToken, err)
	}
	formattedCode := normCode[:4] + "-" + normCode[4:]

	fp := strings.TrimSpace(p.F)
	if fp != "" && !joinTokenFingerprintRegex.MatchString(fp) {
		return JoinTokenPayload{}, fmt.Errorf("%w: invalid fingerprint %q", ErrInvalidJoinToken, p.F)
	}

	return JoinTokenPayload{
		V: JoinTokenVersion,
		R: relayURL,
		A: agentID,
		C: formattedCode,
		F: fp,
	}, nil
}

// EncodeJoinToken validates, normalizes, and encodes a JoinTokenPayload as
// "dmj1_" + unpadded Base64Url(compact UTF-8 JSON).
func EncodeJoinToken(p JoinTokenPayload) (string, error) {
	if p.V == 0 {
		p.V = JoinTokenVersion
	}
	normalized, err := validateAndNormalizeJoinTokenPayload(p)
	if err != nil {
		return "", err
	}
	rawJSON, err := json.Marshal(normalized)
	if err != nil {
		return "", fmt.Errorf("%w: marshal payload: %v", ErrInvalidJoinToken, err)
	}
	token := JoinTokenPrefix + base64.RawURLEncoding.EncodeToString(rawJSON)
	if len(token) > MaxJoinTokenLength {
		return "", fmt.Errorf("%w: token length %d exceeds max %d", ErrInvalidJoinToken, len(token), MaxJoinTokenLength)
	}
	return token, nil
}

// ParseJoinToken strictly validates and decodes a dmj1_ join token string.
func ParseJoinToken(raw string) (JoinTokenPayload, error) {
	trimmed := strings.TrimSpace(raw)
	if trimmed == "" {
		return JoinTokenPayload{}, fmt.Errorf("%w: empty token", ErrInvalidJoinToken)
	}
	if len(trimmed) > MaxJoinTokenLength {
		return JoinTokenPayload{}, fmt.Errorf("%w: token length %d exceeds max %d", ErrInvalidJoinToken, len(trimmed), MaxJoinTokenLength)
	}
	if !strings.HasPrefix(trimmed, JoinTokenPrefix) {
		return JoinTokenPayload{}, fmt.Errorf("%w: missing prefix %q", ErrInvalidJoinToken, JoinTokenPrefix)
	}

	encoded := strings.TrimPrefix(trimmed, JoinTokenPrefix)
	if encoded == "" || strings.ContainsRune(encoded, '=') {
		return JoinTokenPayload{}, fmt.Errorf("%w: invalid base64url body", ErrInvalidJoinToken)
	}
	rawJSON, err := base64.RawURLEncoding.DecodeString(encoded)
	if err != nil {
		return JoinTokenPayload{}, fmt.Errorf("%w: decode base64url: %v", ErrInvalidJoinToken, err)
	}

	var payload JoinTokenPayload
	if err := json.Unmarshal(rawJSON, &payload); err != nil {
		return JoinTokenPayload{}, fmt.Errorf("%w: decode json: %v", ErrInvalidJoinToken, err)
	}
	return validateAndNormalizeJoinTokenPayload(payload)
}
