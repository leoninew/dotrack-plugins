package v1_test

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"crypto/ecdh"
	"crypto/ed25519"
	"crypto/hkdf"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"

	v1 "github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay/protocol/v1"
)

type framesFixture struct {
	Version          uint8             `json:"version"`
	HeaderSizeBytes  int               `json:"headerSizeBytes"`
	AgentIDPattern   string            `json:"agentIdPattern"`
	DefaultRelayRepo string            `json:"defaultRelayRepo"`
	Limits           map[string]int    `json:"limits"`
	Flags            map[string]uint16 `json:"flags"`
	ExitCodes        map[string]int    `json:"exitCodes"`
	FrameTypes       map[string]uint8  `json:"frameTypes"`
	ErrorCodes       []string          `json:"errorCodes"`
	ValidAgentIDs    []string          `json:"validAgentIds"`
	InvalidAgentIDs  []string          `json:"invalidAgentIds"`
	JSONSamples      []struct {
		Name      string          `json:"name"`
		Version   uint8           `json:"version"`
		Type      uint8           `json:"type"`
		StreamID  uint32          `json:"streamId"`
		Flags     uint16          `json:"flags"`
		HeaderHex string          `json:"headerHex"`
		Payload   json.RawMessage `json:"payload"`
	} `json:"jsonSamples"`
	BinarySamples []struct {
		Name       string `json:"name"`
		Version    uint8  `json:"version"`
		Type       uint8  `json:"type"`
		StreamID   uint32 `json:"streamId"`
		Flags      uint16 `json:"flags"`
		WireHex    string `json:"wireHex"`
		PayloadHex string `json:"payloadHex"`
	} `json:"binarySamples"`
	InvalidFrames []struct {
		Name          string `json:"name"`
		WireHex       string `json:"wireHex"`
		ExpectedError string `json:"expectedError"`
	} `json:"invalidFrames"`
}

func loadFramesFixture(t *testing.T) framesFixture {
	t.Helper()
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "frames.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared fixture %s: %v", fixturePath, err)
	}
	var fx framesFixture
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal fixture: %v", err)
	}
	return fx
}

func TestSharedFramesFixtureConstantsAndIdentifiers(t *testing.T) {
	fx := loadFramesFixture(t)

	if fx.Version != v1.Version {
		t.Fatalf("version mismatch: go=%d fixture=%d", v1.Version, fx.Version)
	}
	if fx.HeaderSizeBytes != v1.HeaderSizeBytes {
		t.Fatalf("headerSizeBytes mismatch: go=%d fixture=%d", v1.HeaderSizeBytes, fx.HeaderSizeBytes)
	}
	if fx.AgentIDPattern != v1.AgentIDPattern || fx.AgentIDPattern != v1.AgentIDRegex.String() {
		t.Fatalf("agentIdPattern mismatch: go=%q fixture=%q", v1.AgentIDPattern, fx.AgentIDPattern)
	}
	if fx.DefaultRelayRepo != v1.DefaultRelayRepo {
		t.Fatalf("defaultRelayRepo mismatch: go=%q fixture=%q", v1.DefaultRelayRepo, fx.DefaultRelayRepo)
	}

	expectedLimits := map[string]int{
		"maxChunkBytes":                 v1.MaxChunkBytes,
		"streamWindowBytes":             v1.StreamWindowBytes,
		"windowReplenishThresholdBytes": v1.WindowReplenishThresholdBytes,
		"maxConcurrentStreams":          v1.MaxConcurrentStreams,
		"maxWsMessageSize":              v1.MaxWSMessageSize,
		"heartbeatIntervalSeconds":      v1.HeartbeatIntervalSeconds,
		"heartbeatTimeoutSeconds":       v1.HeartbeatTimeoutSeconds,
	}
	if len(fx.Limits) != len(expectedLimits) {
		t.Fatalf("limits count mismatch: fixture=%d go=%d", len(fx.Limits), len(expectedLimits))
	}
	for k, want := range expectedLimits {
		if got, ok := fx.Limits[k]; !ok || got != want {
			t.Fatalf("limit %s mismatch: fixture=%d (%v), go=%d", k, got, ok, want)
		}
	}

	expectedFlags := map[string]uint16{
		"none":      v1.FlagNone,
		"fin":       v1.FlagFin,
		"binary":    v1.FlagBinary,
		"encrypted": v1.FlagEncrypted,
	}
	if len(fx.Flags) != len(expectedFlags) {
		t.Fatalf("flags count mismatch: fixture=%d go=%d", len(fx.Flags), len(expectedFlags))
	}
	for k, want := range expectedFlags {
		if got, ok := fx.Flags[k]; !ok || got != want {
			t.Fatalf("flag %s mismatch: fixture=%d (%v), go=%d", k, got, ok, want)
		}
	}

	expectedExitCodes := map[string]int{
		"success":         v1.ExitSuccess,
		"runtimeError":    v1.ExitRuntimeError,
		"usageError":      v1.ExitUsageError,
		"commandNotFound": v1.ExitCommandNotFound,
		"cancelled":       v1.ExitCancelled,
		"transportError":  v1.ExitTransportError,
	}
	if len(fx.ExitCodes) != len(expectedExitCodes) {
		t.Fatalf("exitCodes count mismatch: fixture=%d go=%d", len(fx.ExitCodes), len(expectedExitCodes))
	}
	for k, want := range expectedExitCodes {
		if got, ok := fx.ExitCodes[k]; !ok || got != want {
			t.Fatalf("exitCode %s mismatch: fixture=%d (%v), go=%d", k, got, ok, want)
		}
	}

	expectedFrameTypes := map[string]v1.FrameType{
		"authHello":                 v1.FrameAuthHello,
		"authOk":                    v1.FrameAuthOK,
		"authError":                 v1.FrameAuthError,
		"ping":                      v1.FramePing,
		"pong":                      v1.FramePong,
		"authChallenge":             v1.FrameAuthChallenge,
		"authResponse":              v1.FrameAuthResponse,
		"pairRequest":               v1.FramePairRequest,
		"pairDecision":              v1.FramePairDecision,
		"grantRevoked":              v1.FrameGrantRevoked,
		"grantRevokedAck":           v1.FrameGrantRevokedAck,
		"deviceAuthChallenge":       v1.FrameDeviceAuthChallenge,
		"deviceAuthChallengeResult": v1.FrameDeviceAuthChallengeResult,
		"deviceAuthExchange":        v1.FrameDeviceAuthExchange,
		"deviceAuthExchangeResult":  v1.FrameDeviceAuthExchangeResult,
		"jobControl":                v1.FrameJobControl,
		"jobControlResult":          v1.FrameJobControlResult,
		"execOpen":                  v1.FrameExecOpen,
		"execStarted":               v1.FrameExecStarted,
		"stdinData":                 v1.FrameStdinData,
		"stdoutData":                v1.FrameStdoutData,
		"stderrData":                v1.FrameStderrData,
		"execSignal":                v1.FrameExecSignal,
		"execExit":                  v1.FrameExecExit,
		"streamWindow":              v1.FrameStreamWindow,
		"streamReset":               v1.FrameStreamReset,
	}
	if len(fx.FrameTypes) != len(expectedFrameTypes) {
		t.Fatalf("frameTypes count mismatch: fixture=%d go=%d", len(fx.FrameTypes), len(expectedFrameTypes))
	}
	for k, want := range expectedFrameTypes {
		got, ok := fx.FrameTypes[k]
		if !ok || got != uint8(want) {
			t.Fatalf("frameType %s mismatch: fixture=%d (%v), go=%d", k, got, ok, want)
		}
		if !v1.IsValidFrameType(want) {
			t.Fatalf("expected frameType %s (%d) to be valid", k, want)
		}
	}

	goCodes := v1.AllErrorCodes()
	if len(fx.ErrorCodes) != len(goCodes) {
		t.Fatalf("errorCodes count mismatch: fixture=%d go=%d", len(fx.ErrorCodes), len(goCodes))
	}
	for i, want := range fx.ErrorCodes {
		if string(goCodes[i]) != want {
			t.Fatalf("errorCode[%d] mismatch: fixture=%q go=%q", i, want, goCodes[i])
		}
	}

	for _, id := range fx.ValidAgentIDs {
		if !v1.IsValidAgentID(id) {
			t.Fatalf("expected valid agentId %q", id)
		}
	}
	for _, id := range fx.InvalidAgentIDs {
		if v1.IsValidAgentID(id) {
			t.Fatalf("expected invalid agentId %q", id)
		}
	}
}

func TestSharedFramesFixtureJSONSamples(t *testing.T) {
	fx := loadFramesFixture(t)
	if len(fx.JSONSamples) == 0 {
		t.Fatal("expected non-empty jsonSamples")
	}

	for _, sample := range fx.JSONSamples {
		t.Run(sample.Name, func(t *testing.T) {
			raw, err := v1.EncodeFrame(v1.FrameType(sample.Type), sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			gotHeaderHex := hex.EncodeToString(raw[:v1.HeaderSizeBytes])
			if gotHeaderHex != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHeaderHex)
			}

			decoded, err := v1.DecodeFrame(raw)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if decoded.Version != sample.Version ||
				decoded.Type != v1.FrameType(sample.Type) ||
				decoded.StreamID != sample.StreamID ||
				decoded.Flags != sample.Flags {
				t.Fatalf("decoded header mismatch: got=%+v want=%+v", decoded, sample)
			}

			// Typed round-trip for every frame type in jsonSamples.
			var typedReencoded []byte
			switch decoded.Type {
			case v1.FrameAuthHello:
				p, err := v1.DecodeJSONPayload[v1.AuthHelloPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthHelloPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthHelloPayload: %v", err)
				}
			case v1.FrameAuthOK:
				p, err := v1.DecodeJSONPayload[v1.AuthOKPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthOKPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthOKPayload: %v", err)
				}
			case v1.FrameAuthError:
				p, err := v1.DecodeJSONPayload[v1.AuthErrorPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthErrorPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthErrorPayload: %v", err)
				}
			case v1.FramePing:
				p, err := v1.DecodeJSONPayload[v1.PingProbePayload](decoded)
				if err != nil {
					t.Fatalf("decode PingProbePayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode PingProbePayload: %v", err)
				}
			case v1.FramePong:
				p, err := v1.DecodeJSONPayload[v1.PongProbePayload](decoded)
				if err != nil {
					t.Fatalf("decode PongProbePayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode PongProbePayload: %v", err)
				}
			case v1.FrameExecOpen:
				p, err := v1.DecodeJSONPayload[v1.ExecOpenPayload](decoded)
				if err != nil {
					t.Fatalf("decode ExecOpenPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode ExecOpenPayload: %v", err)
				}
			case v1.FrameExecStarted:
				p, err := v1.DecodeJSONPayload[v1.ExecStartedPayload](decoded)
				if err != nil {
					t.Fatalf("decode ExecStartedPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode ExecStartedPayload: %v", err)
				}
			case v1.FrameExecSignal:
				p, err := v1.DecodeJSONPayload[v1.ExecSignalPayload](decoded)
				if err != nil {
					t.Fatalf("decode ExecSignalPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode ExecSignalPayload: %v", err)
				}
			case v1.FrameExecExit:
				p, err := v1.DecodeJSONPayload[v1.ExecExitPayload](decoded)
				if err != nil {
					t.Fatalf("decode ExecExitPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode ExecExitPayload: %v", err)
				}
			case v1.FrameStreamWindow:
				p, err := v1.DecodeJSONPayload[v1.StreamWindowPayload](decoded)
				if err != nil {
					t.Fatalf("decode StreamWindowPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode StreamWindowPayload: %v", err)
				}
			case v1.FrameStreamReset:
				p, err := v1.DecodeJSONPayload[v1.StreamResetPayload](decoded)
				if err != nil {
					t.Fatalf("decode StreamResetPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode StreamResetPayload: %v", err)
				}
			default:
				t.Fatalf("unhandled json sample frame type %d", decoded.Type)
			}

			if got := hex.EncodeToString(typedReencoded[:v1.HeaderSizeBytes]); got != sample.HeaderHex {
				t.Fatalf("typed reencoded headerHex mismatch: want=%s got=%s", sample.HeaderHex, got)
			}
			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample json: %v", err)
			}
			if err := json.Unmarshal(typedReencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal typed json: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("typed JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}
}

func TestSharedFramesFixtureBinarySamples(t *testing.T) {
	fx := loadFramesFixture(t)
	if len(fx.BinarySamples) == 0 {
		t.Fatal("expected non-empty binarySamples")
	}

	for _, sample := range fx.BinarySamples {
		t.Run(sample.Name, func(t *testing.T) {
			wire, err := hex.DecodeString(sample.WireHex)
			if err != nil {
				t.Fatalf("decode wireHex: %v", err)
			}
			wantPayload, err := hex.DecodeString(sample.PayloadHex)
			if err != nil {
				t.Fatalf("decode payloadHex: %v", err)
			}

			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if decoded.Version != sample.Version ||
				decoded.Type != v1.FrameType(sample.Type) ||
				decoded.StreamID != sample.StreamID ||
				decoded.Flags != sample.Flags {
				t.Fatalf("decoded header mismatch: got=%+v want=%+v", decoded, sample)
			}
			if !bytes.Equal(decoded.Payload, wantPayload) {
				t.Fatalf("payload mismatch: want=%x got=%x", wantPayload, decoded.Payload)
			}

			reencoded, err := v1.EncodeFrame(decoded.Type, decoded.StreamID, decoded.Flags, decoded.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if gotHex := hex.EncodeToString(reencoded); gotHex != sample.WireHex {
				t.Fatalf("wireHex mismatch: want=%s got=%s", sample.WireHex, gotHex)
			}
		})
	}
}

func TestSharedFramesFixtureInvalidFrames(t *testing.T) {
	fx := loadFramesFixture(t)
	if len(fx.InvalidFrames) == 0 {
		t.Fatal("expected non-empty invalidFrames")
	}

	for _, sample := range fx.InvalidFrames {
		t.Run(sample.Name, func(t *testing.T) {
			wire, err := hex.DecodeString(sample.WireHex)
			if err != nil {
				t.Fatalf("decode wireHex: %v", err)
			}
			_, err = v1.DecodeFrame(wire)
			if err == nil {
				t.Fatalf("expected error %q, got nil", sample.ExpectedError)
			}
			switch sample.ExpectedError {
			case "frame_too_short":
				if !errors.Is(err, v1.ErrFrameTooShort) {
					t.Fatalf("expected ErrFrameTooShort, got %v", err)
				}
			case "unsupported_version":
				if !errors.Is(err, v1.ErrUnsupportedVersion) {
					t.Fatalf("expected ErrUnsupportedVersion, got %v", err)
				}
			case "unknown_frame_type":
				if !errors.Is(err, v1.ErrUnknownFrameType) {
					t.Fatalf("expected ErrUnknownFrameType, got %v", err)
				}
			default:
				t.Fatalf("unhandled expectedError %q", sample.ExpectedError)
			}
		})
	}
}

func TestControlPriorityAndSignals(t *testing.T) {
	controlCases := []struct {
		ft       v1.FrameType
		streamID uint32
	}{
		{v1.FrameAuthHello, 0},
		{v1.FrameAuthOK, 0},
		{v1.FrameAuthError, 0},
		{v1.FramePing, 0},
		{v1.FramePong, 0},
		{v1.FrameAuthChallenge, 0},
		{v1.FrameAuthResponse, 0},
		{v1.FrameGrantSelfRevoke, 0},
		{v1.FrameGrantSelfRevokeResult, 0},
		{v1.FrameExecSignal, 1},
		{v1.FrameStreamWindow, 42},
		{v1.FrameStreamReset, 42},
		{v1.FrameStreamReset, 0},
	}
	for _, tc := range controlCases {
		if !v1.IsControlPriority(tc.ft, tc.streamID) {
			t.Fatalf("expected control priority for type=%d stream=%d", tc.ft, tc.streamID)
		}
	}

	dataCases := []struct {
		ft       v1.FrameType
		streamID uint32
	}{
		{v1.FrameExecOpen, 1},
		{v1.FrameExecStarted, 1},
		{v1.FrameStdinData, 1},
		{v1.FrameStdoutData, 1},
		{v1.FrameStderrData, 1},
		{v1.FrameExecExit, 1},
	}
	for _, tc := range dataCases {
		if v1.IsControlPriority(tc.ft, tc.streamID) {
			t.Fatalf("expected data priority for type=%d stream=%d", tc.ft, tc.streamID)
		}
	}

	for _, sig := range []string{"SIGINT", "SIGTERM", "SIGKILL"} {
		if !v1.IsValidSignal(sig) {
			t.Fatalf("expected valid signal %q", sig)
		}
	}
	for _, sig := range []string{"", "SIGHUP", "kill", "sigint"} {
		if v1.IsValidSignal(sig) {
			t.Fatalf("expected invalid signal %q", sig)
		}
	}
}

func TestSharedDeviceAuthFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "device_auth.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared device_auth fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		ClientDeviceIDPattern  string         `json:"clientDeviceIdPattern"`
		ClaimSecretHeader      string         `json:"claimSecretHeader"`
		KeyAlgorithm           string         `json:"keyAlgorithm"`
		PairingPolicy          map[string]int `json:"pairingPolicy"`
		ValidClientDeviceIDs   []string       `json:"validClientDeviceIds"`
		InvalidClientDeviceIDs []string       `json:"invalidClientDeviceIds"`
		Ed25519Vector          struct {
			SeedHex            string `json:"seedHex"`
			SeedBase64Url      string `json:"seedBase64Url"`
			PublicKeyHex       string `json:"publicKeyHex"`
			PublicKeyBase64Url string `json:"publicKeyBase64Url"`
			Fingerprint        string `json:"fingerprint"`
			AgentID            string `json:"agentId"`
			ClientDeviceID     string `json:"clientDeviceId"`
			PairProof          struct {
				IssuedAt           string `json:"issuedAt"`
				CanonicalMessage   string `json:"canonicalMessage"`
				SignatureBase64Url string `json:"signatureBase64Url"`
			} `json:"pairProof"`
			DeviceAuth struct {
				ChallengeID        string `json:"challengeId"`
				Nonce              string `json:"nonce"`
				CanonicalMessage   string `json:"canonicalMessage"`
				SignatureBase64Url string `json:"signatureBase64Url"`
			} `json:"deviceAuth"`
		} `json:"ed25519Vector"`
		FrameSamples []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"frameSamples"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal device_auth.json: %v", err)
	}

	if fx.ClientDeviceIDPattern != v1.ClientDeviceIDPattern || fx.ClientDeviceIDPattern != v1.ClientDeviceIDRegex.String() {
		t.Fatalf("clientDeviceIdPattern mismatch: go=%q fixture=%q", v1.ClientDeviceIDPattern, fx.ClientDeviceIDPattern)
	}
	if fx.ClaimSecretHeader != v1.ClaimSecretHeader {
		t.Fatalf("claimSecretHeader mismatch: go=%q fixture=%q", v1.ClaimSecretHeader, fx.ClaimSecretHeader)
	}
	if fx.KeyAlgorithm != v1.KeyAlgorithmEd25519 {
		t.Fatalf("keyAlgorithm mismatch: go=%q fixture=%q", v1.KeyAlgorithmEd25519, fx.KeyAlgorithm)
	}

	expectedPolicy := map[string]int{
		"defaultTtlSeconds":     v1.DefaultPairingTTLSeconds,
		"maxTtlSeconds":         v1.MaxPairingTTLSeconds,
		"claimMemoryTtlSeconds": v1.ClaimMemoryTTLSeconds,
		"challengeTtlSeconds":   v1.ChallengeTTLSeconds,
		"deviceTokenTtlSeconds": v1.DeviceTokenTTLSeconds,
		"proofMaxSkewSeconds":   v1.ProofMaxSkewSeconds,
		"rateLimitPerMinute":    v1.DefaultPairRateLimitPerMinute,
		"maxPendingPerAgent":    v1.DefaultPairMaxPendingPerAgent,
		"maxGlobalPairings":     v1.MaxGlobalPairings,
	}
	if len(fx.PairingPolicy) != len(expectedPolicy) {
		t.Fatalf("pairingPolicy count mismatch: fixture=%d go=%d", len(fx.PairingPolicy), len(expectedPolicy))
	}
	for k, want := range expectedPolicy {
		if got, ok := fx.PairingPolicy[k]; !ok || got != want {
			t.Fatalf("pairingPolicy[%s] mismatch: fixture=%d (%v) go=%d", k, got, ok, want)
		}
	}

	for _, id := range fx.ValidClientDeviceIDs {
		if !v1.IsValidClientDeviceID(id) {
			t.Fatalf("expected valid clientDeviceId %q", id)
		}
	}
	for _, id := range fx.InvalidClientDeviceIDs {
		if v1.IsValidClientDeviceID(id) {
			t.Fatalf("expected invalid clientDeviceId %q", id)
		}
	}

	// Verify RFC 8032 Ed25519 deterministic key derivation, fingerprint, and canonical signatures.
	vec := fx.Ed25519Vector
	seedFromHex, err := hex.DecodeString(vec.SeedHex)
	if err != nil {
		t.Fatalf("decode seedHex: %v", err)
	}
	seedFromB64, err := base64.RawURLEncoding.DecodeString(vec.SeedBase64Url)
	if err != nil {
		t.Fatalf("decode seedBase64Url: %v", err)
	}
	if !bytes.Equal(seedFromHex, seedFromB64) {
		t.Fatal("seedHex and seedBase64Url mismatch")
	}

	priv := ed25519.NewKeyFromSeed(seedFromHex)
	pub := priv.Public().(ed25519.PublicKey)

	if gotHex := hex.EncodeToString(pub); gotHex != vec.PublicKeyHex {
		t.Fatalf("publicKeyHex mismatch: want=%s got=%s", vec.PublicKeyHex, gotHex)
	}
	gotPubB64 := base64.RawURLEncoding.EncodeToString(pub)
	if gotPubB64 != vec.PublicKeyBase64Url {
		t.Fatalf("publicKeyBase64Url mismatch: want=%s got=%s", vec.PublicKeyBase64Url, gotPubB64)
	}
	decodedPub, err := v1.DecodeEd25519PublicKey(vec.PublicKeyBase64Url)
	if err != nil || !bytes.Equal(decodedPub, pub) {
		t.Fatalf("DecodeEd25519PublicKey mismatch: err=%v", err)
	}
	if gotFP := v1.PublicKeyFingerprint(pub); gotFP != vec.Fingerprint {
		t.Fatalf("fingerprint mismatch: want=%s got=%s", vec.Fingerprint, gotFP)
	}

	pairMsg := v1.BuildPairProofMessage(vec.AgentID, vec.ClientDeviceID, fx.KeyAlgorithm, vec.PublicKeyBase64Url, vec.PairProof.IssuedAt)
	if pairMsg != vec.PairProof.CanonicalMessage {
		t.Fatalf("pairProof canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.PairProof.CanonicalMessage, pairMsg)
	}
	gotPairSig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(pairMsg)))
	if gotPairSig != vec.PairProof.SignatureBase64Url {
		t.Fatalf("pairProof signature mismatch:\nwant=%s\ngot =%s", vec.PairProof.SignatureBase64Url, gotPairSig)
	}
	if !v1.VerifyEd25519Signature(pub, pairMsg, gotPairSig) {
		t.Fatal("VerifyEd25519Signature failed for valid pair-proof")
	}
	if v1.VerifyEd25519Signature(pub, pairMsg+"x", gotPairSig) {
		t.Fatal("VerifyEd25519Signature accepted tampered pair-proof")
	}

	authMsg := v1.BuildDeviceAuthMessage(vec.AgentID, vec.ClientDeviceID, vec.DeviceAuth.ChallengeID, vec.DeviceAuth.Nonce)
	if authMsg != vec.DeviceAuth.CanonicalMessage {
		t.Fatalf("deviceAuth canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.DeviceAuth.CanonicalMessage, authMsg)
	}
	gotAuthSig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(authMsg)))
	if gotAuthSig != vec.DeviceAuth.SignatureBase64Url {
		t.Fatalf("deviceAuth signature mismatch:\nwant=%s\ngot =%s", vec.DeviceAuth.SignatureBase64Url, gotAuthSig)
	}
	if !v1.VerifyEd25519Signature(pub, authMsg, gotAuthSig) {
		t.Fatal("VerifyEd25519Signature failed for valid device-auth")
	}
	if v1.VerifyEd25519Signature(pub, authMsg+"x", gotAuthSig) {
		t.Fatal("VerifyEd25519Signature accepted tampered device-auth")
	}

	// Verify all 8 device-auth control frames (types 10..17).
	if len(fx.FrameSamples) != 8 {
		t.Fatalf("expected 8 device_auth frame samples, got %d", len(fx.FrameSamples))
	}
	for _, sample := range fx.FrameSamples {
		t.Run(sample.Name, func(t *testing.T) {
			ft := v1.FrameType(sample.Type)
			if !v1.IsControlPriority(ft, sample.StreamID) {
				t.Fatalf("frame %s (type=%d) must be control priority", sample.Name, sample.Type)
			}
			wire, err := v1.EncodeFrame(ft, sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if gotHex := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); gotHex != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHex)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}

			var typedReencoded []byte
			switch decoded.Type {
			case v1.FramePairRequest:
				p, err := v1.DecodeJSONPayload[v1.PairRequestPayload](decoded)
				if err != nil {
					t.Fatalf("decode PairRequestPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode PairRequestPayload: %v", err)
				}
			case v1.FramePairDecision:
				p, err := v1.DecodeJSONPayload[v1.PairDecisionPayload](decoded)
				if err != nil {
					t.Fatalf("decode PairDecisionPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode PairDecisionPayload: %v", err)
				}
			case v1.FrameGrantRevoked:
				p, err := v1.DecodeJSONPayload[v1.GrantRevokedPayload](decoded)
				if err != nil {
					t.Fatalf("decode GrantRevokedPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode GrantRevokedPayload: %v", err)
				}
			case v1.FrameGrantRevokedAck:
				p, err := v1.DecodeJSONPayload[v1.GrantRevokedAckPayload](decoded)
				if err != nil {
					t.Fatalf("decode GrantRevokedAckPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode GrantRevokedAckPayload: %v", err)
				}
			case v1.FrameDeviceAuthChallenge:
				p, err := v1.DecodeJSONPayload[v1.DeviceAuthChallengePayload](decoded)
				if err != nil {
					t.Fatalf("decode DeviceAuthChallengePayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode DeviceAuthChallengePayload: %v", err)
				}
			case v1.FrameDeviceAuthChallengeResult:
				p, err := v1.DecodeJSONPayload[v1.DeviceAuthChallengeResultPayload](decoded)
				if err != nil {
					t.Fatalf("decode DeviceAuthChallengeResultPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode DeviceAuthChallengeResultPayload: %v", err)
				}
			case v1.FrameDeviceAuthExchange:
				p, err := v1.DecodeJSONPayload[v1.DeviceAuthExchangePayload](decoded)
				if err != nil {
					t.Fatalf("decode DeviceAuthExchangePayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode DeviceAuthExchangePayload: %v", err)
				}
			case v1.FrameDeviceAuthExchangeResult:
				p, err := v1.DecodeJSONPayload[v1.DeviceAuthExchangeResultPayload](decoded)
				if err != nil {
					t.Fatalf("decode DeviceAuthExchangeResultPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode DeviceAuthExchangeResultPayload: %v", err)
				}
			default:
				t.Fatalf("unexpected frame type %d", decoded.Type)
			}

			if gotHex := hex.EncodeToString(typedReencoded[:v1.HeaderSizeBytes]); gotHex != sample.HeaderHex {
				t.Fatalf("typed headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHex)
			}
			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample json: %v", err)
			}
			if err := json.Unmarshal(typedReencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal typed json: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("typed round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}
}

func TestSharedStage3FixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "stage3.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared stage3 fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		Constants struct {
			E2EEAadPrefix      string `json:"e2eeAadPrefix"`
			E2EEAlgorithm      string `json:"e2eeAlgorithm"`
			E2EEInfoA2C        string `json:"e2eeInfoA2C"`
			E2EEInfoC2A        string `json:"e2eeInfoC2A"`
			E2EEMaxPlaintext   int    `json:"e2eeMaxPlaintextLen"`
			E2EEOverheadBytes  int    `json:"e2eeOverheadBytes"`
			E2EESaltPrefix     string `json:"e2eeSaltPrefix"`
		} `json:"constants"`
		Flags            map[string]uint16 `json:"flags"`
		Stage3ErrorCodes []string          `json:"stage3ErrorCodes"`
		Stage3FrameTypes map[string]uint8  `json:"stage3FrameTypes"`
		E2EEVector       struct {
			RequestID                 string `json:"requestId"`
			ClientPrivateKeyHex       string `json:"clientPrivateKeyHex"`
			ClientPrivateKeyBase64Url string `json:"clientPrivateKeyBase64Url"`
			ClientPublicKeyHex        string `json:"clientPublicKeyHex"`
			ClientPublicKeyBase64Url  string `json:"clientPublicKeyBase64Url"`
			AgentPrivateKeyHex        string `json:"agentPrivateKeyHex"`
			AgentPrivateKeyBase64Url  string `json:"agentPrivateKeyBase64Url"`
			AgentPublicKeyHex         string `json:"agentPublicKeyHex"`
			AgentPublicKeyBase64Url   string `json:"agentPublicKeyBase64Url"`
			SharedSecretHex           string `json:"sharedSecretHex"`
			SaltHex                   string `json:"saltHex"`
			C2AKeyHex                 string `json:"c2aKeyHex"`
			C2ABaseIvHex              string `json:"c2aBaseIvHex"`
			A2CKeyHex                 string `json:"a2cKeyHex"`
			A2CBaseIvHex              string `json:"a2cBaseIvHex"`
			EncryptedFrames           []struct {
				Name                string `json:"name"`
				Version             uint8  `json:"version"`
				Type                uint8  `json:"type"`
				StreamID            uint32 `json:"streamId"`
				Flags               uint16 `json:"flags"`
				Direction           string `json:"direction"`
				Seq                 uint64 `json:"seq"`
				HeaderHex           string `json:"headerHex"`
				NonceHex            string `json:"nonceHex"`
				AadHex              string `json:"aadHex"`
				PlaintextHex        string `json:"plaintextHex"`
				EncryptedPayloadHex string `json:"encryptedPayloadHex"`
				WireHex             string `json:"wireHex"`
			} `json:"encryptedFrames"`
		} `json:"e2eeVector"`
		JSONSamples []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"jsonSamples"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal stage3.json: %v", err)
	}

	if fx.Constants.E2EEAlgorithm != v1.E2EEAlgorithmX25519AES256GCM ||
		fx.Constants.E2EESaltPrefix != v1.E2EESaltPrefix ||
		fx.Constants.E2EEInfoC2A != v1.E2EEInfoC2A ||
		fx.Constants.E2EEInfoA2C != v1.E2EEInfoA2C ||
		fx.Constants.E2EEAadPrefix != v1.E2EEAadPrefix ||
		fx.Constants.E2EEOverheadBytes != v1.E2EEOverheadBytes ||
		fx.Constants.E2EEMaxPlaintext != v1.E2EEMaxPlaintextLen {
		t.Fatalf("stage3 constants mismatch: %+v", fx.Constants)
	}
	if fx.Flags["encrypted"] != v1.FlagEncrypted {
		t.Fatalf("FlagEncrypted mismatch: fixture=%d go=%d", fx.Flags["encrypted"], v1.FlagEncrypted)
	}
	if fx.Stage3FrameTypes["jobControl"] != uint8(v1.FrameJobControl) ||
		fx.Stage3FrameTypes["jobControlResult"] != uint8(v1.FrameJobControlResult) {
		t.Fatalf("stage3FrameTypes mismatch: %+v", fx.Stage3FrameTypes)
	}
	if !v1.IsControlPriority(v1.FrameJobControl, 0) || !v1.IsControlPriority(v1.FrameJobControlResult, 0) {
		t.Fatal("JOB_CONTROL and JOB_CONTROL_RESULT must be control priority")
	}

	// Verify stage3 error codes exist in AllErrorCodes.
	allCodes := make(map[string]bool)
	for _, c := range v1.AllErrorCodes() {
		allCodes[string(c)] = true
	}
	for _, want := range fx.Stage3ErrorCodes {
		if !allCodes[want] {
			t.Fatalf("missing stage3 error code %q in AllErrorCodes()", want)
		}
	}

	// Verify all 3 Stage 3 JSON samples.
	if len(fx.JSONSamples) != 3 {
		t.Fatalf("expected 3 stage3 jsonSamples, got %d", len(fx.JSONSamples))
	}
	for _, sample := range fx.JSONSamples {
		t.Run(sample.Name, func(t *testing.T) {
			wire, err := v1.EncodeFrame(v1.FrameType(sample.Type), sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if got := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); got != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, got)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			var reencoded []byte
			switch decoded.Type {
			case v1.FrameAuthHello:
				p, err := v1.DecodeJSONPayload[v1.AuthHelloPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthHelloPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthHelloPayload: %v", err)
				}
			case v1.FrameJobControl:
				p, err := v1.DecodeJSONPayload[v1.JobControlPayload](decoded)
				if err != nil {
					t.Fatalf("decode JobControlPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode JobControlPayload: %v", err)
				}
			case v1.FrameJobControlResult:
				p, err := v1.DecodeJSONPayload[v1.JobControlResultPayload](decoded)
				if err != nil {
					t.Fatalf("decode JobControlResultPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode JobControlResultPayload: %v", err)
				}
			default:
				t.Fatalf("unexpected sample type %d", decoded.Type)
			}
			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample: %v", err)
			}
			if err := json.Unmarshal(reencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal reencoded: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("stage3 typed JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}

	// Verify RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM deterministic E2EE vector using Go stdlib.
	vec := fx.E2EEVector
	curve := ecdh.X25519()

	clientPrivBytes, err := hex.DecodeString(vec.ClientPrivateKeyHex)
	if err != nil {
		t.Fatalf("decode clientPrivateKeyHex: %v", err)
	}
	if base64.RawURLEncoding.EncodeToString(clientPrivBytes) != vec.ClientPrivateKeyBase64Url {
		t.Fatal("client private key base64url mismatch")
	}
	clientPriv, err := curve.NewPrivateKey(clientPrivBytes)
	if err != nil {
		t.Fatalf("client NewPrivateKey: %v", err)
	}
	clientPub := clientPriv.PublicKey()
	if hex.EncodeToString(clientPub.Bytes()) != vec.ClientPublicKeyHex ||
		base64.RawURLEncoding.EncodeToString(clientPub.Bytes()) != vec.ClientPublicKeyBase64Url {
		t.Fatal("client X25519 public key mismatch")
	}

	agentPrivBytes, err := hex.DecodeString(vec.AgentPrivateKeyHex)
	if err != nil {
		t.Fatalf("decode agentPrivateKeyHex: %v", err)
	}
	if base64.RawURLEncoding.EncodeToString(agentPrivBytes) != vec.AgentPrivateKeyBase64Url {
		t.Fatal("agent private key base64url mismatch")
	}
	agentPriv, err := curve.NewPrivateKey(agentPrivBytes)
	if err != nil {
		t.Fatalf("agent NewPrivateKey: %v", err)
	}
	agentPub := agentPriv.PublicKey()
	if hex.EncodeToString(agentPub.Bytes()) != vec.AgentPublicKeyHex ||
		base64.RawURLEncoding.EncodeToString(agentPub.Bytes()) != vec.AgentPublicKeyBase64Url {
		t.Fatal("agent X25519 public key mismatch")
	}

	sharedC, err := clientPriv.ECDH(agentPub)
	if err != nil {
		t.Fatalf("client ECDH: %v", err)
	}
	sharedA, err := agentPriv.ECDH(clientPub)
	if err != nil {
		t.Fatalf("agent ECDH: %v", err)
	}
	if !bytes.Equal(sharedC, sharedA) || hex.EncodeToString(sharedC) != vec.SharedSecretHex {
		t.Fatalf("X25519 shared secret mismatch: want=%s got=%x", vec.SharedSecretHex, sharedC)
	}

	saltInput := fmt.Sprintf("%s\n%s\n%s\n%s",
		v1.E2EESaltPrefix, vec.RequestID, vec.ClientPublicKeyBase64Url, vec.AgentPublicKeyBase64Url)
	salt := sha256.Sum256([]byte(saltInput))
	if hex.EncodeToString(salt[:]) != vec.SaltHex {
		t.Fatalf("saltHex mismatch: want=%s got=%x", vec.SaltHex, salt)
	}

	c2aMat, err := hkdf.Key(sha256.New, sharedC, salt[:], v1.E2EEInfoC2A, 44)
	if err != nil {
		t.Fatalf("hkdf c2a: %v", err)
	}
	a2cMat, err := hkdf.Key(sha256.New, sharedC, salt[:], v1.E2EEInfoA2C, 44)
	if err != nil {
		t.Fatalf("hkdf a2c: %v", err)
	}
	c2aKey, c2aBaseIv := c2aMat[:32], c2aMat[32:44]
	a2cKey, a2cBaseIv := a2cMat[:32], a2cMat[32:44]

	if hex.EncodeToString(c2aKey) != vec.C2AKeyHex || hex.EncodeToString(c2aBaseIv) != vec.C2ABaseIvHex {
		t.Fatalf("c2a derived material mismatch: key=%x iv=%x", c2aKey, c2aBaseIv)
	}
	if hex.EncodeToString(a2cKey) != vec.A2CKeyHex || hex.EncodeToString(a2cBaseIv) != vec.A2CBaseIvHex {
		t.Fatalf("a2c derived material mismatch: key=%x iv=%x", a2cKey, a2cBaseIv)
	}

	newGCM := func(key []byte) cipher.AEAD {
		blk, err := aes.NewCipher(key)
		if err != nil {
			t.Fatalf("aes.NewCipher: %v", err)
		}
		gcm, err := cipher.NewGCM(blk)
		if err != nil {
			t.Fatalf("cipher.NewGCM: %v", err)
		}
		return gcm
	}
	c2aGCM := newGCM(c2aKey)
	a2cGCM := newGCM(a2cKey)

	if len(vec.EncryptedFrames) != 4 {
		t.Fatalf("expected 4 encryptedFrames, got %d", len(vec.EncryptedFrames))
	}
	for _, ef := range vec.EncryptedFrames {
		t.Run("e2ee_"+ef.Name, func(t *testing.T) {
			var (
				gcm    cipher.AEAD
				baseIv []byte
			)
			if ef.Direction == "c2a" {
				gcm, baseIv = c2aGCM, c2aBaseIv
			} else {
				gcm, baseIv = a2cGCM, a2cBaseIv
			}

			nonce := append([]byte(nil), baseIv...)
			nonce[0] ^= ef.Type
			var seqBE [8]byte
			binary.BigEndian.PutUint64(seqBE[:], ef.Seq)
			for i := 0; i < 8; i++ {
				nonce[4+i] ^= seqBE[i]
			}
			if hex.EncodeToString(nonce) != ef.NonceHex {
				t.Fatalf("nonceHex mismatch: want=%s got=%x", ef.NonceHex, nonce)
			}

			aad := make([]byte, 0, len(v1.E2EEAadPrefix)+12)
			aad = append(aad, v1.E2EEAadPrefix...)
			aad = append(aad, ef.Version, ef.Type)
			aad = binary.BigEndian.AppendUint16(aad, ef.Flags)
			aad = binary.BigEndian.AppendUint64(aad, ef.Seq)
			if hex.EncodeToString(aad) != ef.AadHex {
				t.Fatalf("aadHex mismatch: want=%s got=%x", ef.AadHex, aad)
			}

			plaintext, err := hex.DecodeString(ef.PlaintextHex)
			if err != nil {
				t.Fatalf("decode plaintextHex: %v", err)
			}
			sealed := gcm.Seal(nil, nonce, plaintext, aad)
			encPayload := make([]byte, 8+len(sealed))
			copy(encPayload[:8], seqBE[:])
			copy(encPayload[8:], sealed)

			if hex.EncodeToString(encPayload) != ef.EncryptedPayloadHex {
				t.Fatalf("encryptedPayloadHex mismatch:\nwant=%s\ngot =%x", ef.EncryptedPayloadHex, encPayload)
			}

			wire, err := v1.EncodeFrame(v1.FrameType(ef.Type), ef.StreamID, ef.Flags, encPayload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if hex.EncodeToString(wire[:v1.HeaderSizeBytes]) != ef.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%x", ef.HeaderHex, wire[:v1.HeaderSizeBytes])
			}
			if hex.EncodeToString(wire) != ef.WireHex {
				t.Fatalf("wireHex mismatch:\nwant=%s\ngot =%x", ef.WireHex, wire)
			}

			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if !decoded.IsEncrypted() {
				t.Fatal("expected decoded frame IsEncrypted() == true")
			}

			opened, err := gcm.Open(nil, nonce, decoded.Payload[8:], aad)
			if err != nil {
				t.Fatalf("gcm.Open: %v", err)
			}
			if !bytes.Equal(opened, plaintext) {
				t.Fatalf("decrypted plaintext mismatch: want=%x got=%x", plaintext, opened)
			}

			// Tampered payload must fail authentication.
			tampered := append([]byte(nil), decoded.Payload[8:]...)
			tampered[len(tampered)-1] ^= 0x01
			if _, err := gcm.Open(nil, nonce, tampered, aad); err == nil {
				t.Fatal("expected tampered GCM ciphertext to fail authentication")
			}
		})
	}
}

func TestSharedUnifiedIdentityFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "unified_identity.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared unified_identity fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		AgentStoreSchemaVersion int               `json:"agentStoreSchemaVersion"`
		FrameTypes              map[string]uint8  `json:"frameTypes"`
		Headers                 map[string]string `json:"headers"`
		Prefixes                map[string]string `json:"prefixes"`
		AgentEd25519Vector      struct {
			AgentID            string `json:"agentId"`
			AgentDeviceID      string `json:"agentDeviceId"`
			SeedHex            string `json:"seedHex"`
			SeedBase64Url      string `json:"seedBase64Url"`
			PublicKeyHex       string `json:"publicKeyHex"`
			PublicKeyBase64Url string `json:"publicKeyBase64Url"`
			Fingerprint        string `json:"fingerprint"`
			TunnelAuth         struct {
				ChallengeID        string `json:"challengeId"`
				Nonce              string `json:"nonce"`
				ExpiresAt          string `json:"expiresAt"`
				CanonicalMessage   string `json:"canonicalMessage"`
				SignatureBase64Url string `json:"signatureBase64Url"`
			} `json:"tunnelAuth"`
			RelayAPIAuth struct {
				Method             string `json:"method"`
				Path               string `json:"path"`
				Timestamp          string `json:"timestamp"`
				CanonicalMessage   string `json:"canonicalMessage"`
				SignatureBase64Url string `json:"signatureBase64Url"`
			} `json:"relayApiAuth"`
			E2EEHandshakeAuth struct {
				RequestID                string `json:"requestId"`
				AgentID                  string `json:"agentId"`
				AgentDeviceID            string `json:"agentDeviceId"`
				ClientEphemeralPublicKey string `json:"clientEphemeralPublicKey"`
				AgentEphemeralPublicKey  string `json:"agentEphemeralPublicKey"`
				CanonicalMessage         string `json:"canonicalMessage"`
				SignatureBase64Url       string `json:"signatureBase64Url"`
			} `json:"e2eeHandshakeAuth"`
		} `json:"agentEd25519Vector"`
		FrameSamples []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"frameSamples"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal unified_identity.json: %v", err)
	}

	if fx.AgentStoreSchemaVersion != 2 {
		t.Fatalf("expected agentStoreSchemaVersion=2, got %d", fx.AgentStoreSchemaVersion)
	}
	if fx.FrameTypes["authChallenge"] != uint8(v1.FrameAuthChallenge) ||
		fx.FrameTypes["authResponse"] != uint8(v1.FrameAuthResponse) {
		t.Fatalf("unified_identity frameTypes mismatch: %+v", fx.FrameTypes)
	}
	if !v1.IsControlPriority(v1.FrameAuthChallenge, 0) || !v1.IsControlPriority(v1.FrameAuthResponse, 0) {
		t.Fatal("AUTH_CHALLENGE and AUTH_RESPONSE must be control priority")
	}

	if fx.Headers["agentId"] != v1.HeaderAgentID ||
		fx.Headers["deviceId"] != v1.HeaderDeviceID ||
		fx.Headers["timestamp"] != v1.HeaderTimestamp ||
		fx.Headers["signature"] != v1.HeaderSignature {
		t.Fatalf("headers mismatch: %+v", fx.Headers)
	}
	if fx.Prefixes["tunnelAuth"] != v1.TunnelAuthPrefix ||
		fx.Prefixes["relayApi"] != v1.RelayAPIPrefix ||
		fx.Prefixes["e2eeHandshake"] != v1.E2EEHandshakePrefix {
		t.Fatalf("prefixes mismatch: %+v", fx.Prefixes)
	}

	// Verify RFC 8032 Test Vector 2 deterministic key derivation, fingerprint, and all 3 signatures.
	vec := fx.AgentEd25519Vector
	seedFromHex, err := hex.DecodeString(vec.SeedHex)
	if err != nil {
		t.Fatalf("decode seedHex: %v", err)
	}
	seedFromB64, err := base64.RawURLEncoding.DecodeString(vec.SeedBase64Url)
	if err != nil {
		t.Fatalf("decode seedBase64Url: %v", err)
	}
	if !bytes.Equal(seedFromHex, seedFromB64) {
		t.Fatal("seedHex and seedBase64Url mismatch")
	}

	priv := ed25519.NewKeyFromSeed(seedFromHex)
	pub := priv.Public().(ed25519.PublicKey)

	if gotHex := hex.EncodeToString(pub); gotHex != vec.PublicKeyHex {
		t.Fatalf("publicKeyHex mismatch: want=%s got=%s", vec.PublicKeyHex, gotHex)
	}
	if gotB64 := base64.RawURLEncoding.EncodeToString(pub); gotB64 != vec.PublicKeyBase64Url {
		t.Fatalf("publicKeyBase64Url mismatch: want=%s got=%s", vec.PublicKeyBase64Url, gotB64)
	}
	decodedPub, err := v1.DecodeEd25519PublicKey(vec.PublicKeyBase64Url)
	if err != nil || !bytes.Equal(decodedPub, pub) {
		t.Fatalf("DecodeEd25519PublicKey failed: err=%v", err)
	}
	if gotFP := v1.PublicKeyFingerprint(pub); gotFP != vec.Fingerprint {
		t.Fatalf("fingerprint mismatch: want=%s got=%s", vec.Fingerprint, gotFP)
	}

	// 1. Tunnel Auth signature
	tunnelMsg := v1.BuildTunnelAuthMessage(
		vec.AgentID, vec.AgentDeviceID, vec.PublicKeyBase64Url,
		vec.TunnelAuth.ChallengeID, vec.TunnelAuth.Nonce,
	)
	if tunnelMsg != vec.TunnelAuth.CanonicalMessage {
		t.Fatalf("tunnelAuth canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.TunnelAuth.CanonicalMessage, tunnelMsg)
	}
	gotTunnelSig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(tunnelMsg)))
	if gotTunnelSig != vec.TunnelAuth.SignatureBase64Url {
		t.Fatalf("tunnelAuth signature mismatch:\nwant=%s\ngot =%s", vec.TunnelAuth.SignatureBase64Url, gotTunnelSig)
	}
	if !v1.VerifyEd25519Signature(pub, tunnelMsg, gotTunnelSig) {
		t.Fatal("VerifyEd25519Signature failed for valid tunnel-auth")
	}
	if v1.VerifyEd25519Signature(pub, tunnelMsg+"x", gotTunnelSig) {
		t.Fatal("VerifyEd25519Signature accepted tampered tunnel-auth")
	}

	// 2. Relay HTTP API signature
	apiMsg := v1.BuildRelayAPIMessage(
		vec.RelayAPIAuth.Method, vec.RelayAPIAuth.Path,
		vec.AgentID, vec.AgentDeviceID, vec.RelayAPIAuth.Timestamp,
	)
	if apiMsg != vec.RelayAPIAuth.CanonicalMessage {
		t.Fatalf("relayApiAuth canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.RelayAPIAuth.CanonicalMessage, apiMsg)
	}
	gotAPISig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(apiMsg)))
	if gotAPISig != vec.RelayAPIAuth.SignatureBase64Url {
		t.Fatalf("relayApiAuth signature mismatch:\nwant=%s\ngot =%s", vec.RelayAPIAuth.SignatureBase64Url, gotAPISig)
	}
	if !v1.VerifyEd25519Signature(pub, apiMsg, gotAPISig) {
		t.Fatal("VerifyEd25519Signature failed for valid relay-api")
	}
	if v1.VerifyEd25519Signature(pub, apiMsg+"x", gotAPISig) {
		t.Fatal("VerifyEd25519Signature accepted tampered relay-api")
	}

	// 3. E2EE Handshake signature
	e2eeMsg := v1.BuildE2EEHandshakeMessage(
		vec.E2EEHandshakeAuth.RequestID,
		vec.E2EEHandshakeAuth.AgentID,
		vec.E2EEHandshakeAuth.AgentDeviceID,
		vec.E2EEHandshakeAuth.ClientEphemeralPublicKey,
		vec.E2EEHandshakeAuth.AgentEphemeralPublicKey,
	)
	if e2eeMsg != vec.E2EEHandshakeAuth.CanonicalMessage {
		t.Fatalf("e2eeHandshakeAuth canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.E2EEHandshakeAuth.CanonicalMessage, e2eeMsg)
	}
	gotE2EESig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(e2eeMsg)))
	if gotE2EESig != vec.E2EEHandshakeAuth.SignatureBase64Url {
		t.Fatalf("e2eeHandshakeAuth signature mismatch:\nwant=%s\ngot =%s", vec.E2EEHandshakeAuth.SignatureBase64Url, gotE2EESig)
	}
	if !v1.VerifyEd25519Signature(pub, e2eeMsg, gotE2EESig) {
		t.Fatal("VerifyEd25519Signature failed for valid e2ee-handshake")
	}
	if v1.VerifyEd25519Signature(pub, e2eeMsg+"x", gotE2EESig) {
		t.Fatal("VerifyEd25519Signature accepted tampered e2ee-handshake")
	}

	// Verify all 6 Stage 4 frame samples.
	if len(fx.FrameSamples) != 6 {
		t.Fatalf("expected 6 unified_identity frameSamples, got %d", len(fx.FrameSamples))
	}
	for _, sample := range fx.FrameSamples {
		t.Run(sample.Name, func(t *testing.T) {
			ft := v1.FrameType(sample.Type)
			wire, err := v1.EncodeFrame(ft, sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if got := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); got != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, got)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			var reencoded []byte
			switch decoded.Type {
			case v1.FrameAuthHello:
				p, err := v1.DecodeJSONPayload[v1.AuthHelloPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthHelloPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthHelloPayload: %v", err)
				}
			case v1.FrameAuthChallenge:
				p, err := v1.DecodeJSONPayload[v1.AuthChallengePayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthChallengePayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthChallengePayload: %v", err)
				}
			case v1.FrameAuthResponse:
				p, err := v1.DecodeJSONPayload[v1.AuthResponsePayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthResponsePayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthResponsePayload: %v", err)
				}
			case v1.FrameAuthOK:
				p, err := v1.DecodeJSONPayload[v1.AuthOKPayload](decoded)
				if err != nil {
					t.Fatalf("decode AuthOKPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode AuthOKPayload: %v", err)
				}
			case v1.FramePairDecision:
				p, err := v1.DecodeJSONPayload[v1.PairDecisionPayload](decoded)
				if err != nil {
					t.Fatalf("decode PairDecisionPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode PairDecisionPayload: %v", err)
				}
			case v1.FrameExecStarted:
				p, err := v1.DecodeJSONPayload[v1.ExecStartedPayload](decoded)
				if err != nil {
					t.Fatalf("decode ExecStartedPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode ExecStartedPayload: %v", err)
				}
			default:
				t.Fatalf("unexpected sample type %d", decoded.Type)
			}

			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample: %v", err)
			}
			if err := json.Unmarshal(reencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal reencoded: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("unified_identity typed JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}
}

func TestSharedJoinCodeFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "join_code.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared join_code fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		DomainPrefix  string         `json:"domainPrefix"`
		Alphabet      string         `json:"alphabet"`
		CodeLength    int            `json:"codeLength"`
		Policy        map[string]int `json:"policy"`
		ErrorCode     string         `json:"errorCode"`
		NormSamples   []struct {
			Input    string `json:"input"`
			Expected string `json:"expected"`
		} `json:"normalizationSamples"`
		InvalidCodes []string `json:"invalidCodes"`
		Vector       struct {
			JoinCodeDisplay     string `json:"joinCodeDisplay"`
			JoinCodeNormalized  string `json:"joinCodeNormalized"`
			AgentID             string `json:"agentId"`
			ClientDeviceID      string `json:"clientDeviceId"`
			ClientPublicKey     string `json:"clientPublicKey"`
			ClientProofIssuedAt string `json:"clientProofIssuedAt"`
			CanonicalMessage    string `json:"canonicalMessage"`
			JoinProofHex        string `json:"joinProofHex"`
			JoinProofBase64Url  string `json:"joinProofBase64Url"`
		} `json:"vector"`
		FrameSample struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"frameSample"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal join_code.json: %v", err)
	}

	if fx.DomainPrefix != v1.JoinCodeDomainPrefix {
		t.Fatalf("domainPrefix mismatch: go=%q fixture=%q", v1.JoinCodeDomainPrefix, fx.DomainPrefix)
	}
	if fx.Alphabet != v1.JoinCodeAlphabet {
		t.Fatalf("alphabet mismatch: go=%q fixture=%q", v1.JoinCodeAlphabet, fx.Alphabet)
	}
	if fx.CodeLength != v1.JoinCodeLength {
		t.Fatalf("codeLength mismatch: go=%d fixture=%d", v1.JoinCodeLength, fx.CodeLength)
	}
	if fx.ErrorCode != string(v1.ErrCodeJoinCodeInvalid) {
		t.Fatalf("errorCode mismatch: go=%q fixture=%q", v1.ErrCodeJoinCodeInvalid, fx.ErrorCode)
	}
	if string(v1.CodeJoinCodeInvalid) != fx.ErrorCode {
		t.Fatalf("CodeJoinCodeInvalid mismatch: go=%q fixture=%q", v1.CodeJoinCodeInvalid, fx.ErrorCode)
	}

	expectedPolicy := map[string]int{
		"defaultTtlSeconds":  v1.JoinCodeDefaultTTLSeconds,
		"minTtlSeconds":      v1.JoinCodeMinTTLSeconds,
		"maxTtlSeconds":      v1.JoinCodeMaxTTLSeconds,
		"defaultMaxUses":     v1.JoinCodeDefaultMaxUses,
		"maxUsesLimit":       v1.JoinCodeMaxUsesLimit,
		"maxFailedAttempts":  v1.JoinCodeMaxFailedAttempts,
		"maxJoinProofLength": v1.MaxJoinProofLength,
	}
	if len(fx.Policy) != len(expectedPolicy) {
		t.Fatalf("policy count mismatch: fixture=%d go=%d", len(fx.Policy), len(expectedPolicy))
	}
	for k, want := range expectedPolicy {
		if got, ok := fx.Policy[k]; !ok || got != want {
			t.Fatalf("policy[%s] mismatch: fixture=%d (%v) go=%d", k, got, ok, want)
		}
	}

	for _, sample := range fx.NormSamples {
		got, err := v1.NormalizeJoinCode(sample.Input)
		if err != nil {
			t.Fatalf("NormalizeJoinCode(%q) unexpected error: %v", sample.Input, err)
		}
		if got != sample.Expected {
			t.Fatalf("NormalizeJoinCode(%q) = %q, want %q", sample.Input, got, sample.Expected)
		}
	}
	for _, invalid := range fx.InvalidCodes {
		if got, err := v1.NormalizeJoinCode(invalid); err == nil {
			t.Fatalf("NormalizeJoinCode(%q) expected error, got %q", invalid, got)
		}
	}

	vec := fx.Vector
	norm, err := v1.NormalizeJoinCode(vec.JoinCodeDisplay)
	if err != nil || norm != vec.JoinCodeNormalized {
		t.Fatalf("NormalizeJoinCode(%q) = %q err=%v, want %q", vec.JoinCodeDisplay, norm, err, vec.JoinCodeNormalized)
	}

	canonical := v1.BuildJoinProofMessage(vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt)
	if canonical != vec.CanonicalMessage {
		t.Fatalf("canonicalMessage mismatch:\nwant=%q\ngot =%q", vec.CanonicalMessage, canonical)
	}

	proofB64, err := v1.ComputeJoinProof(vec.JoinCodeDisplay, vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt)
	if err != nil {
		t.Fatalf("ComputeJoinProof: %v", err)
	}
	if proofB64 != vec.JoinProofBase64Url {
		t.Fatalf("joinProofBase64Url mismatch:\nwant=%s\ngot =%s", vec.JoinProofBase64Url, proofB64)
	}
	proofRaw, err := base64.RawURLEncoding.DecodeString(proofB64)
	if err != nil {
		t.Fatalf("decode proofB64: %v", err)
	}
	if hex.EncodeToString(proofRaw) != vec.JoinProofHex {
		t.Fatalf("joinProofHex mismatch:\nwant=%s\ngot =%x", vec.JoinProofHex, proofRaw)
	}

	if !v1.VerifyJoinProof(vec.JoinCodeDisplay, vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt, proofB64) {
		t.Fatal("VerifyJoinProof rejected valid proof")
	}
	if !v1.VerifyJoinProof(vec.JoinCodeNormalized, vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt, proofB64) {
		t.Fatal("VerifyJoinProof rejected valid proof with normalized code")
	}
	// Tampering any field or join code must fail.
	if v1.VerifyJoinProof("AAAA-BBBB", vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt, proofB64) {
		t.Fatal("VerifyJoinProof accepted wrong join code")
	}
	if v1.VerifyJoinProof(vec.JoinCodeDisplay, vec.AgentID+"x", vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt, proofB64) {
		t.Fatal("VerifyJoinProof accepted tampered agentId")
	}
	if v1.VerifyJoinProof(vec.JoinCodeDisplay, vec.AgentID, vec.ClientDeviceID, vec.ClientPublicKey, vec.ClientProofIssuedAt, proofB64+"x") {
		t.Fatal("VerifyJoinProof accepted tampered proof")
	}

	// Verify pair_request_with_join_proof frame bidirectional round-trip.
	sample := fx.FrameSample
	wire, err := v1.EncodeFrame(v1.FrameType(sample.Type), sample.StreamID, sample.Flags, sample.Payload)
	if err != nil {
		t.Fatalf("EncodeFrame(%s): %v", sample.Name, err)
	}
	if got := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); got != sample.HeaderHex {
		t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, got)
	}
	decoded, err := v1.DecodeFrame(wire)
	if err != nil {
		t.Fatalf("DecodeFrame(%s): %v", sample.Name, err)
	}
	if decoded.Type != v1.FramePairRequest || decoded.StreamID != 0 {
		t.Fatalf("unexpected decoded frame: %+v", decoded)
	}
	p, err := v1.DecodeJSONPayload[v1.PairRequestPayload](decoded)
	if err != nil {
		t.Fatalf("DecodeJSONPayload PairRequestPayload: %v", err)
	}
	if p.JoinProof != vec.JoinProofBase64Url {
		t.Fatalf("JoinProof mismatch: want=%s got=%s", vec.JoinProofBase64Url, p.JoinProof)
	}
	reencoded, err := v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
	if err != nil {
		t.Fatalf("EncodeJSONFrame PairRequestPayload: %v", err)
	}
	var wantObj, gotObj any
	if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
		t.Fatalf("unmarshal sample: %v", err)
	}
	if err := json.Unmarshal(reencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
		t.Fatalf("unmarshal reencoded: %v", err)
	}
	if !reflect.DeepEqual(wantObj, gotObj) {
		t.Fatalf("join_code PairRequestPayload JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
	}
}

func TestSharedFileTransferFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "file_transfer.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared file_transfer fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		Constants  map[string]int   `json:"constants"`
		FrameTypes map[string]uint8 `json:"frameTypes"`
		ErrorCodes []string         `json:"errorCodes"`
		SampleFile struct {
			Chunk0Hex    string `json:"chunk0Hex"`
			Chunk1Hex    string `json:"chunk1Hex"`
			PrefixBytes  int    `json:"prefixBytes"`
			PrefixSha256 string `json:"prefixSha256"`
			TotalBytes   int    `json:"totalBytes"`
			FullSha256   string `json:"fullSha256"`
		} `json:"sampleFile"`
		JSONSamples []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"jsonSamples"`
		BinarySamples []struct {
			Name       string `json:"name"`
			Version    uint8  `json:"version"`
			Type       uint8  `json:"type"`
			StreamID   uint32 `json:"streamId"`
			Flags      uint16 `json:"flags"`
			HeaderHex  string `json:"headerHex"`
			PayloadHex string `json:"payloadHex"`
			WireHex    string `json:"wireHex"`
		} `json:"binarySamples"`
		E2EEVector struct {
			RequestID                 string `json:"requestId"`
			AgentID                   string `json:"agentId"`
			AgentDeviceID             string `json:"agentDeviceId"`
			AgentEd25519PublicKey     string `json:"agentEd25519PublicKey"`
			ClientPrivateKeyBase64Url string `json:"clientPrivateKeyBase64Url"`
			ClientPublicKeyBase64Url  string `json:"clientPublicKeyBase64Url"`
			AgentPrivateKeyBase64Url  string `json:"agentPrivateKeyBase64Url"`
			AgentPublicKeyBase64Url   string `json:"agentPublicKeyBase64Url"`
			HandshakeSignature        string `json:"handshakeSignature"`
			SharedSecretHex           string `json:"sharedSecretHex"`
			SaltHex                   string `json:"saltHex"`
			C2AKeyHex                 string `json:"c2aKeyHex"`
			C2ABaseIvHex              string `json:"c2aBaseIvHex"`
			A2CKeyHex                 string `json:"a2cKeyHex"`
			A2CBaseIvHex              string `json:"a2cBaseIvHex"`
			EncryptedFrames           []struct {
				Name                string `json:"name"`
				Version             uint8  `json:"version"`
				Type                uint8  `json:"type"`
				StreamID            uint32 `json:"streamId"`
				Flags               uint16 `json:"flags"`
				Direction           string `json:"direction"`
				Seq                 uint64 `json:"seq"`
				HeaderHex           string `json:"headerHex"`
				NonceHex            string `json:"nonceHex"`
				AadHex              string `json:"aadHex"`
				PlaintextHex        string `json:"plaintextHex"`
				EncryptedPayloadHex string `json:"encryptedPayloadHex"`
				WireHex             string `json:"wireHex"`
			} `json:"encryptedFrames"`
		} `json:"e2eeVector"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal file_transfer.json: %v", err)
	}

	// 1. Constants
	expectedConstants := map[string]int{
		"defaultFileChunkBytes":         v1.DefaultFileChunkBytes,
		"minFileChunkBytes":             v1.MinFileChunkBytes,
		"maxFileChunkBytes":             v1.MaxFileChunkBytes,
		"defaultFileWindowBytes":        v1.DefaultFileWindowBytes,
		"minFileWindowBytes":            v1.MinFileWindowBytes,
		"maxFileWindowBytes":            v1.MaxFileWindowBytes,
		"defaultFileIdleTimeoutSeconds": v1.DefaultFileIdleTimeoutSeconds,
		"defaultMaxTransferStreams":     v1.DefaultMaxTransferStreams,
	}
	if len(fx.Constants) != len(expectedConstants) {
		t.Fatalf("file_transfer constants count mismatch: fixture=%d go=%d", len(fx.Constants), len(expectedConstants))
	}
	for k, want := range expectedConstants {
		if got, ok := fx.Constants[k]; !ok || got != want {
			t.Fatalf("constant %s mismatch: fixture=%d (%v) go=%d", k, got, ok, want)
		}
	}

	// 2. Frame types (30..33) are valid and use Data priority queue.
	expectedFrameTypes := map[string]v1.FrameType{
		"fileOpen":  v1.FrameFileOpen,
		"fileReady": v1.FrameFileReady,
		"fileChunk": v1.FrameFileChunk,
		"fileDone":  v1.FrameFileDone,
	}
	if len(fx.FrameTypes) != len(expectedFrameTypes) {
		t.Fatalf("file_transfer frameTypes count mismatch: fixture=%d go=%d", len(fx.FrameTypes), len(expectedFrameTypes))
	}
	for k, want := range expectedFrameTypes {
		if got, ok := fx.FrameTypes[k]; !ok || got != uint8(want) {
			t.Fatalf("frameType %s mismatch: fixture=%d (%v) go=%d", k, got, ok, want)
		}
		if !v1.IsValidFrameType(want) {
			t.Fatalf("expected frameType %s (%d) to be valid", k, want)
		}
		if v1.IsControlPriority(want, 1) {
			t.Fatalf("expected frameType %s (%d) on stream 1 to be data priority", k, want)
		}
	}

	// 3. Error codes (9 codes)
	goFileCodes := v1.FileTransferErrorCodes()
	if len(fx.ErrorCodes) != len(goFileCodes) {
		t.Fatalf("file_transfer errorCodes count mismatch: fixture=%d go=%d", len(fx.ErrorCodes), len(goFileCodes))
	}
	for i, want := range fx.ErrorCodes {
		if string(goFileCodes[i]) != want {
			t.Fatalf("file_transfer errorCode[%d] mismatch: fixture=%q go=%q", i, want, goFileCodes[i])
		}
	}

	// 4. Sample file integrity (prefix & full SHA-256)
	c0, err := hex.DecodeString(fx.SampleFile.Chunk0Hex)
	if err != nil {
		t.Fatalf("decode chunk0Hex: %v", err)
	}
	c1, err := hex.DecodeString(fx.SampleFile.Chunk1Hex)
	if err != nil {
		t.Fatalf("decode chunk1Hex: %v", err)
	}
	full := append(append([]byte(nil), c0...), c1...)
	if len(c0) != fx.SampleFile.PrefixBytes || len(full) != fx.SampleFile.TotalBytes {
		t.Fatalf("sampleFile lengths mismatch: c0=%d full=%d", len(c0), len(full))
	}
	pHash := sha256.Sum256(c0)
	fHash := sha256.Sum256(full)
	if hex.EncodeToString(pHash[:]) != fx.SampleFile.PrefixSha256 || hex.EncodeToString(fHash[:]) != fx.SampleFile.FullSha256 {
		t.Fatalf("sampleFile hashes mismatch: prefix=%x full=%x", pHash, fHash)
	}

	// 5. All 4 JSON samples round-trip
	if len(fx.JSONSamples) != 4 {
		t.Fatalf("expected 4 file_transfer jsonSamples, got %d", len(fx.JSONSamples))
	}
	for _, sample := range fx.JSONSamples {
		t.Run(sample.Name, func(t *testing.T) {
			ft := v1.FrameType(sample.Type)
			wire, err := v1.EncodeFrame(ft, sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if got := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); got != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, got)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			var reencoded []byte
			switch decoded.Type {
			case v1.FrameFileOpen:
				p, err := v1.DecodeJSONPayload[v1.FileOpenPayload](decoded)
				if err != nil {
					t.Fatalf("decode FileOpenPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode FileOpenPayload: %v", err)
				}
			case v1.FrameFileReady:
				p, err := v1.DecodeJSONPayload[v1.FileReadyPayload](decoded)
				if err != nil {
					t.Fatalf("decode FileReadyPayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode FileReadyPayload: %v", err)
				}
			case v1.FrameFileDone:
				p, err := v1.DecodeJSONPayload[v1.FileDonePayload](decoded)
				if err != nil {
					t.Fatalf("decode FileDonePayload: %v", err)
				}
				reencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode FileDonePayload: %v", err)
				}
			default:
				t.Fatalf("unexpected file_transfer json sample type %d", decoded.Type)
			}

			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample: %v", err)
			}
			if err := json.Unmarshal(reencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal reencoded: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("file_transfer JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}

	// 6. All 2 binary samples
	if len(fx.BinarySamples) != 2 {
		t.Fatalf("expected 2 file_transfer binarySamples, got %d", len(fx.BinarySamples))
	}
	for _, sample := range fx.BinarySamples {
		t.Run(sample.Name, func(t *testing.T) {
			wire, err := hex.DecodeString(sample.WireHex)
			if err != nil {
				t.Fatalf("decode wireHex: %v", err)
			}
			wantPayload, err := hex.DecodeString(sample.PayloadHex)
			if err != nil {
				t.Fatalf("decode payloadHex: %v", err)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if decoded.Version != sample.Version || decoded.Type != v1.FrameType(sample.Type) ||
				decoded.StreamID != sample.StreamID || decoded.Flags != sample.Flags ||
				!bytes.Equal(decoded.Payload, wantPayload) {
				t.Fatalf("decoded binary sample mismatch: got=%+v", decoded)
			}
			reencoded, err := v1.EncodeFrame(decoded.Type, decoded.StreamID, decoded.Flags, decoded.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if hex.EncodeToString(reencoded[:v1.HeaderSizeBytes]) != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%x", sample.HeaderHex, reencoded[:v1.HeaderSizeBytes])
			}
			if hex.EncodeToString(reencoded) != sample.WireHex {
				t.Fatalf("wireHex mismatch: want=%s got=%x", sample.WireHex, reencoded)
			}
		})
	}

	// 7. E2EE handshake Ed25519 signature + X25519/HKDF-SHA256/AES-256-GCM 4 encrypted FILE_CHUNK frames.
	vec := fx.E2EEVector
	agentEdPub, err := v1.DecodeEd25519PublicKey(vec.AgentEd25519PublicKey)
	if err != nil {
		t.Fatalf("DecodeEd25519PublicKey: %v", err)
	}
	hsMsg := v1.BuildE2EEHandshakeMessage(
		vec.RequestID, vec.AgentID, vec.AgentDeviceID,
		vec.ClientPublicKeyBase64Url, vec.AgentPublicKeyBase64Url,
	)
	if !v1.VerifyEd25519Signature(agentEdPub, hsMsg, vec.HandshakeSignature) {
		t.Fatal("VerifyEd25519Signature failed for file_transfer E2EE handshake")
	}
	if v1.VerifyEd25519Signature(agentEdPub, hsMsg+"x", vec.HandshakeSignature) {
		t.Fatal("VerifyEd25519Signature accepted tampered file_transfer E2EE handshake")
	}

	curve := ecdh.X25519()
	clientPrivRaw, err := base64.RawURLEncoding.DecodeString(vec.ClientPrivateKeyBase64Url)
	if err != nil {
		t.Fatalf("decode clientPrivateKey: %v", err)
	}
	agentPrivRaw, err := base64.RawURLEncoding.DecodeString(vec.AgentPrivateKeyBase64Url)
	if err != nil {
		t.Fatalf("decode agentPrivateKey: %v", err)
	}
	clientPriv, err := curve.NewPrivateKey(clientPrivRaw)
	if err != nil {
		t.Fatalf("client NewPrivateKey: %v", err)
	}
	agentPriv, err := curve.NewPrivateKey(agentPrivRaw)
	if err != nil {
		t.Fatalf("agent NewPrivateKey: %v", err)
	}
	sharedSecret, err := clientPriv.ECDH(agentPriv.PublicKey())
	if err != nil || hex.EncodeToString(sharedSecret) != vec.SharedSecretHex {
		t.Fatalf("sharedSecret mismatch: got=%x err=%v", sharedSecret, err)
	}

	saltInput := fmt.Sprintf("%s\n%s\n%s\n%s",
		v1.E2EESaltPrefix, vec.RequestID, vec.ClientPublicKeyBase64Url, vec.AgentPublicKeyBase64Url)
	salt := sha256.Sum256([]byte(saltInput))
	if hex.EncodeToString(salt[:]) != vec.SaltHex {
		t.Fatalf("saltHex mismatch: want=%s got=%x", vec.SaltHex, salt)
	}

	c2aMat, err := hkdf.Key(sha256.New, sharedSecret, salt[:], v1.E2EEInfoC2A, 44)
	if err != nil {
		t.Fatalf("hkdf c2a: %v", err)
	}
	a2cMat, err := hkdf.Key(sha256.New, sharedSecret, salt[:], v1.E2EEInfoA2C, 44)
	if err != nil {
		t.Fatalf("hkdf a2c: %v", err)
	}
	c2aKey, c2aBaseIv := c2aMat[:32], c2aMat[32:44]
	a2cKey, a2cBaseIv := a2cMat[:32], a2cMat[32:44]
	if hex.EncodeToString(c2aKey) != vec.C2AKeyHex || hex.EncodeToString(c2aBaseIv) != vec.C2ABaseIvHex {
		t.Fatalf("c2a key/iv mismatch: key=%x iv=%x", c2aKey, c2aBaseIv)
	}
	if hex.EncodeToString(a2cKey) != vec.A2CKeyHex || hex.EncodeToString(a2cBaseIv) != vec.A2CBaseIvHex {
		t.Fatalf("a2c key/iv mismatch: key=%x iv=%x", a2cKey, a2cBaseIv)
	}

	newGCM := func(key []byte) cipher.AEAD {
		blk, err := aes.NewCipher(key)
		if err != nil {
			t.Fatalf("aes.NewCipher: %v", err)
		}
		gcm, err := cipher.NewGCM(blk)
		if err != nil {
			t.Fatalf("cipher.NewGCM: %v", err)
		}
		return gcm
	}
	c2aGCM := newGCM(c2aKey)
	a2cGCM := newGCM(a2cKey)

	if len(vec.EncryptedFrames) != 4 {
		t.Fatalf("expected 4 file_transfer encryptedFrames, got %d", len(vec.EncryptedFrames))
	}
	for _, ef := range vec.EncryptedFrames {
		t.Run("e2ee_"+ef.Name, func(t *testing.T) {
			var (
				gcm    cipher.AEAD
				baseIv []byte
			)
			if ef.Direction == "c2a" {
				gcm, baseIv = c2aGCM, c2aBaseIv
			} else {
				gcm, baseIv = a2cGCM, a2cBaseIv
			}

			nonce := append([]byte(nil), baseIv...)
			nonce[0] ^= ef.Type
			var seqBE [8]byte
			binary.BigEndian.PutUint64(seqBE[:], ef.Seq)
			for i := 0; i < 8; i++ {
				nonce[4+i] ^= seqBE[i]
			}
			if hex.EncodeToString(nonce) != ef.NonceHex {
				t.Fatalf("nonceHex mismatch: want=%s got=%x", ef.NonceHex, nonce)
			}

			aad := make([]byte, 0, len(v1.E2EEAadPrefix)+12)
			aad = append(aad, v1.E2EEAadPrefix...)
			aad = append(aad, ef.Version, ef.Type)
			aad = binary.BigEndian.AppendUint16(aad, ef.Flags)
			aad = binary.BigEndian.AppendUint64(aad, ef.Seq)
			if hex.EncodeToString(aad) != ef.AadHex {
				t.Fatalf("aadHex mismatch: want=%s got=%x", ef.AadHex, aad)
			}

			plaintext, err := hex.DecodeString(ef.PlaintextHex)
			if err != nil {
				t.Fatalf("decode plaintextHex: %v", err)
			}
			sealed := gcm.Seal(nil, nonce, plaintext, aad)
			encPayload := make([]byte, 8+len(sealed))
			copy(encPayload[:8], seqBE[:])
			copy(encPayload[8:], sealed)

			if hex.EncodeToString(encPayload) != ef.EncryptedPayloadHex {
				t.Fatalf("encryptedPayloadHex mismatch:\nwant=%s\ngot =%x", ef.EncryptedPayloadHex, encPayload)
			}

			wire, err := v1.EncodeFrame(v1.FrameType(ef.Type), ef.StreamID, ef.Flags, encPayload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if hex.EncodeToString(wire[:v1.HeaderSizeBytes]) != ef.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%x", ef.HeaderHex, wire[:v1.HeaderSizeBytes])
			}
			if hex.EncodeToString(wire) != ef.WireHex {
				t.Fatalf("wireHex mismatch:\nwant=%s\ngot =%x", ef.WireHex, wire)
			}

			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if !decoded.IsEncrypted() || !decoded.IsBinary() {
				t.Fatal("expected decoded encrypted FILE_CHUNK to have FlagEncrypted and FlagBinary")
			}
			opened, err := gcm.Open(nil, nonce, decoded.Payload[8:], aad)
			if err != nil {
				t.Fatalf("gcm.Open: %v", err)
			}
			if !bytes.Equal(opened, plaintext) {
				t.Fatalf("decrypted plaintext mismatch: want=%x got=%x", plaintext, opened)
			}

			// Tampered ciphertext must fail authentication.
			tampered := append([]byte(nil), decoded.Payload[8:]...)
			tampered[len(tampered)-1] ^= 0x01
			if _, err := gcm.Open(nil, nonce, tampered, aad); err == nil {
				t.Fatal("expected tampered GCM ciphertext to fail authentication")
			}
		})
	}
}

func TestSharedFileTransferExtFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "file_transfer_ext.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared file_transfer_ext fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		Constants struct {
			EntryTypeFile               string `json:"entryTypeFile"`
			EntryTypeDirectory          string `json:"entryTypeDirectory"`
			CompressionNone             string `json:"compressionNone"`
			CompressionGzip             string `json:"compressionGzip"`
			MaxDirectoryExcludePatterns int    `json:"maxDirectoryExcludePatterns"`
			MaxDirectoryEntries         int    `json:"maxDirectoryEntries"`
		} `json:"constants"`
		ValidEntryTypes     []string `json:"validEntryTypes"`
		InvalidEntryTypes   []string `json:"invalidEntryTypes"`
		ValidCompressions   []string `json:"validCompressions"`
		InvalidCompressions []string `json:"invalidCompressions"`
		JSONSamples         []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"jsonSamples"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal file_transfer_ext.json: %v", err)
	}

	// Verify constants.
	if fx.Constants.EntryTypeFile != v1.FileEntryTypeFile ||
		fx.Constants.EntryTypeDirectory != v1.FileEntryTypeDirectory ||
		fx.Constants.CompressionNone != v1.FileCompressionNone ||
		fx.Constants.CompressionGzip != v1.FileCompressionGzip ||
		fx.Constants.MaxDirectoryExcludePatterns != v1.MaxDirectoryExcludePatterns ||
		fx.Constants.MaxDirectoryEntries != v1.MaxDirectoryEntries {
		t.Fatalf("file_transfer_ext constants mismatch: %+v", fx.Constants)
	}

	// Verify entry type & compression validators.
	for _, et := range fx.ValidEntryTypes {
		if !v1.IsValidFileEntryType(et) {
			t.Fatalf("expected valid entryType %q to pass", et)
		}
	}
	for _, et := range fx.InvalidEntryTypes {
		if v1.IsValidFileEntryType(et) {
			t.Fatalf("expected invalid entryType %q to fail", et)
		}
	}
	for _, c := range fx.ValidCompressions {
		if !v1.IsValidFileCompression(c) {
			t.Fatalf("expected valid compression %q to pass", c)
		}
	}
	for _, c := range fx.InvalidCompressions {
		if v1.IsValidFileCompression(c) {
			t.Fatalf("expected invalid compression %q to fail", c)
		}
	}

	// Verify all 4 jsonSamples headerHex + typed round-trip.
	if len(fx.JSONSamples) != 4 {
		t.Fatalf("expected 4 jsonSamples in file_transfer_ext.json, got %d", len(fx.JSONSamples))
	}
	for _, sample := range fx.JSONSamples {
		t.Run(sample.Name, func(t *testing.T) {
			encoded, err := v1.EncodeFrame(v1.FrameType(sample.Type), sample.StreamID, sample.Flags, sample.Payload)
			if err != nil {
				t.Fatalf("EncodeFrame: %v", err)
			}
			if gotHeader := hex.EncodeToString(encoded[:v1.HeaderSizeBytes]); gotHeader != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHeader)
			}
			decoded, err := v1.DecodeFrame(encoded)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}

			var typed any
			switch v1.FrameType(sample.Type) {
			case v1.FrameFileOpen:
				p, err := v1.DecodeJSONPayload[v1.FileOpenPayload](decoded)
				if err != nil {
					t.Fatalf("decode FileOpenPayload: %v", err)
				}
				typed = p
			case v1.FrameFileReady:
				p, err := v1.DecodeJSONPayload[v1.FileReadyPayload](decoded)
				if err != nil {
					t.Fatalf("decode FileReadyPayload: %v", err)
				}
				typed = p
			case v1.FrameFileDone:
				p, err := v1.DecodeJSONPayload[v1.FileDonePayload](decoded)
				if err != nil {
					t.Fatalf("decode FileDonePayload: %v", err)
				}
				typed = p
			default:
				t.Fatalf("unexpected frame type %d in file_transfer_ext.json", sample.Type)
			}

			reencoded, err := v1.EncodeJSONFrame(v1.FrameType(sample.Type), sample.StreamID, sample.Flags, typed)
			if err != nil {
				t.Fatalf("reencode typed frame: %v", err)
			}
			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample: %v", err)
			}
			if err := json.Unmarshal(reencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal reencoded: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("file_transfer_ext typed JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}
}

func TestSharedJoinTokenFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "join_token.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared join_token fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		ProtocolVersion uint8 `json:"protocolVersion"`
		Constants       struct {
			Prefix                      string `json:"prefix"`
			Version                     int    `json:"version"`
			MaxTokenLength              int    `json:"maxTokenLength"`
			UpDefaultJoinCodeTtlSeconds int    `json:"upDefaultJoinCodeTtlSeconds"`
		} `json:"constants"`
		ValidTokens []struct {
			Name    string              `json:"name"`
			Token   string              `json:"token"`
			Payload v1.JoinTokenPayload `json:"payload"`
		} `json:"validTokens"`
		InvalidTokens []struct {
			Name  string `json:"name"`
			Token string `json:"token"`
		} `json:"invalidTokens"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal join_token.json: %v", err)
	}

	if fx.ProtocolVersion != v1.Version {
		t.Fatalf("protocolVersion mismatch: want=%d got=%d", v1.Version, fx.ProtocolVersion)
	}
	if fx.Constants.Prefix != v1.JoinTokenPrefix ||
		fx.Constants.Version != v1.JoinTokenVersion ||
		fx.Constants.MaxTokenLength != v1.MaxJoinTokenLength ||
		fx.Constants.UpDefaultJoinCodeTtlSeconds != v1.UpDefaultJoinCodeTtlSeconds {
		t.Fatalf("join_token constants mismatch: %+v", fx.Constants)
	}

	if len(fx.ValidTokens) == 0 {
		t.Fatal("expected at least one validToken in join_token.json")
	}
	for _, sample := range fx.ValidTokens {
		t.Run("valid_"+sample.Name, func(t *testing.T) {
			parsed, err := v1.ParseJoinToken(sample.Token)
			if err != nil {
				t.Fatalf("ParseJoinToken failed: %v", err)
			}
			if parsed != sample.Payload {
				t.Fatalf("parsed payload mismatch:\nwant=%+v\ngot =%+v", sample.Payload, parsed)
			}

			encoded, err := v1.EncodeJoinToken(sample.Payload)
			if err != nil {
				t.Fatalf("EncodeJoinToken failed: %v", err)
			}
			if encoded != sample.Token {
				t.Fatalf("encoded token mismatch:\nwant=%s\ngot =%s", sample.Token, encoded)
			}

			// Verify trimming surrounding whitespace on parse and normalizing trailing slash + unformatted join code on encode.
			trimmedParsed, err := v1.ParseJoinToken("  " + sample.Token + "\n")
			if err != nil || trimmedParsed != sample.Payload {
				t.Fatalf("ParseJoinToken with whitespace failed: got=%+v err=%v", trimmedParsed, err)
			}
			unnormalized := sample.Payload
			unnormalized.R = sample.Payload.R + "/"
			unnormalized.C = strings.ToLower(strings.ReplaceAll(sample.Payload.C, "-", ""))
			reencoded, err := v1.EncodeJoinToken(unnormalized)
			if err != nil || reencoded != sample.Token {
				t.Fatalf("EncodeJoinToken normalization mismatch: want=%s got=%s err=%v", sample.Token, reencoded, err)
			}
		})
	}

	if len(fx.InvalidTokens) == 0 {
		t.Fatal("expected invalidTokens in join_token.json")
	}
	for _, bad := range fx.InvalidTokens {
		t.Run("invalid_"+bad.Name, func(t *testing.T) {
			if got, err := v1.ParseJoinToken(bad.Token); err == nil {
				t.Fatalf("expected ParseJoinToken(%q) to fail, got %+v", bad.Token, got)
			} else if !errors.Is(err, v1.ErrInvalidJoinToken) {
				t.Fatalf("expected ErrInvalidJoinToken, got %v", err)
			}
		})
	}

	// Token exceeding MaxJoinTokenLength must be rejected.
	oversized := v1.JoinTokenPrefix + strings.Repeat("a", v1.MaxJoinTokenLength)
	if _, err := v1.ParseJoinToken(oversized); !errors.Is(err, v1.ErrInvalidJoinToken) {
		t.Fatalf("expected oversized token to fail with ErrInvalidJoinToken, got %v", err)
	}
}

func TestSharedSymmetricUnbindFixtureContract(t *testing.T) {
	fixturePath := filepath.Join("..", "..", "..", "..", "protocol", "mirror-v1", "fixtures", "symmetric_unbind.json")
	raw, err := os.ReadFile(fixturePath)
	if err != nil {
		t.Fatalf("read shared symmetric_unbind fixture %s: %v", fixturePath, err)
	}

	var fx struct {
		DomainPrefix   string           `json:"domainPrefix"`
		MaxSkewSeconds int              `json:"maxSkewSeconds"`
		FrameTypes     map[string]uint8 `json:"frameTypes"`
		Ed25519Vector  struct {
			SeedHex                    string `json:"seedHex"`
			SeedBase64Url              string `json:"seedBase64Url"`
			PublicKeyHex               string `json:"publicKeyHex"`
			PublicKeyBase64Url         string `json:"publicKeyBase64Url"`
			Fingerprint                string `json:"fingerprint"`
			AgentID                    string `json:"agentId"`
			ClientDeviceID             string `json:"clientDeviceId"`
			GrantID                    string `json:"grantId"`
			Timestamp                  string `json:"timestamp"`
			CanonicalMessage           string `json:"canonicalMessage"`
			CanonicalPayload           string `json:"canonicalPayload"`
			CanonicalPayloadHex        string `json:"canonicalPayloadHex"`
			SignatureBase64Url         string `json:"signatureBase64Url"`
			TamperedGrantID            string `json:"tamperedGrantId"`
			TamperedSignatureBase64Url string `json:"tamperedSignatureBase64Url"`
		} `json:"ed25519Vector"`
		FrameSamples []struct {
			Name      string          `json:"name"`
			Version   uint8           `json:"version"`
			Type      uint8           `json:"type"`
			StreamID  uint32          `json:"streamId"`
			Flags     uint16          `json:"flags"`
			HeaderHex string          `json:"headerHex"`
			WireHex   string          `json:"wireHex"`
			Payload   json.RawMessage `json:"payload"`
		} `json:"frameSamples"`
		HTTPSamples struct {
			Method    string          `json:"method"`
			Path      string          `json:"path"`
			Request   json.RawMessage `json:"request"`
			Responses map[string]struct {
				Status int             `json:"status"`
				Body   json.RawMessage `json:"body"`
			} `json:"responses"`
		} `json:"httpSamples"`
	}
	if err := json.Unmarshal(raw, &fx); err != nil {
		t.Fatalf("unmarshal symmetric_unbind.json: %v", err)
	}

	if fx.DomainPrefix != v1.SelfRevokeDomainPrefix {
		t.Fatalf("domainPrefix mismatch: want=%q got=%q", fx.DomainPrefix, v1.SelfRevokeDomainPrefix)
	}
	if fx.MaxSkewSeconds != v1.SelfRevokeMaxSkewSeconds {
		t.Fatalf("maxSkewSeconds mismatch: want=%d got=%d", fx.MaxSkewSeconds, v1.SelfRevokeMaxSkewSeconds)
	}

	wantFrameTypes := map[string]v1.FrameType{
		"grantSelfRevoke":       v1.FrameGrantSelfRevoke,
		"grantSelfRevokeResult": v1.FrameGrantSelfRevokeResult,
	}
	if len(fx.FrameTypes) != len(wantFrameTypes) {
		t.Fatalf("frameTypes count mismatch: fixture=%d go=%d", len(fx.FrameTypes), len(wantFrameTypes))
	}
	for k, want := range wantFrameTypes {
		got, ok := fx.FrameTypes[k]
		if !ok || got != uint8(want) {
			t.Fatalf("frameType %s mismatch: fixture=%d (%v) go=%d", k, got, ok, want)
		}
		if !v1.IsValidFrameType(want) {
			t.Fatalf("expected frameType %s (%d) to be valid", k, want)
		}
		if !v1.IsControlPriority(want, 0) {
			t.Fatalf("expected frameType %s (%d) to be control priority", k, want)
		}
		// Even with non-zero streamID, control frame switch keeps control priority.
		if !v1.IsControlPriority(want, 1) {
			t.Fatalf("expected frameType %s (%d) to stay control priority", k, want)
		}
	}

	vec := fx.Ed25519Vector
	seedHex, err := hex.DecodeString(vec.SeedHex)
	if err != nil {
		t.Fatalf("decode seedHex: %v", err)
	}
	seedB64, err := base64.RawURLEncoding.DecodeString(vec.SeedBase64Url)
	if err != nil {
		t.Fatalf("decode seedBase64Url: %v", err)
	}
	if !bytes.Equal(seedHex, seedB64) {
		t.Fatal("seedHex and seedBase64Url mismatch")
	}

	priv := ed25519.NewKeyFromSeed(seedHex)
	pub := priv.Public().(ed25519.PublicKey)
	if got := hex.EncodeToString(pub); got != vec.PublicKeyHex {
		t.Fatalf("publicKeyHex mismatch: want=%s got=%s", vec.PublicKeyHex, got)
	}
	if got := base64.RawURLEncoding.EncodeToString(pub); got != vec.PublicKeyBase64Url {
		t.Fatalf("publicKeyBase64Url mismatch: want=%s got=%s", vec.PublicKeyBase64Url, got)
	}
	if got := v1.PublicKeyFingerprint(pub); got != vec.Fingerprint {
		t.Fatalf("fingerprint mismatch: want=%s got=%s", vec.Fingerprint, got)
	}

	canonical := v1.BuildSelfRevokeMessage(vec.AgentID, vec.ClientDeviceID, vec.GrantID, vec.Timestamp)
	if canonical != vec.CanonicalMessage || canonical != vec.CanonicalPayload {
		t.Fatalf("canonical message mismatch:\nwant=%q\ngot =%q", vec.CanonicalMessage, canonical)
	}
	if gotHex := hex.EncodeToString([]byte(canonical)); gotHex != vec.CanonicalPayloadHex {
		t.Fatalf("canonicalPayloadHex mismatch: want=%s got=%s", vec.CanonicalPayloadHex, gotHex)
	}
	gotSig := base64.RawURLEncoding.EncodeToString(ed25519.Sign(priv, []byte(canonical)))
	if gotSig != vec.SignatureBase64Url {
		t.Fatalf("signature mismatch: want=%s got=%s", vec.SignatureBase64Url, gotSig)
	}
	if !v1.VerifyEd25519Signature(pub, canonical, vec.SignatureBase64Url) {
		t.Fatal("VerifyEd25519Signature rejected valid self-revoke vector")
	}

	tamperedCanonical := v1.BuildSelfRevokeMessage(vec.AgentID, vec.ClientDeviceID, vec.TamperedGrantID, vec.Timestamp)
	if v1.VerifyEd25519Signature(pub, tamperedCanonical, vec.SignatureBase64Url) {
		t.Fatal("VerifyEd25519Signature accepted tampered grantId")
	}
	if v1.VerifyEd25519Signature(pub, canonical, vec.TamperedSignatureBase64Url) {
		t.Fatal("VerifyEd25519Signature accepted tampered signature")
	}
	if !v1.IsValidGrantID(vec.GrantID) {
		t.Fatalf("expected valid grantId %q", vec.GrantID)
	}
	for _, bad := range []string{"", "grt_", "bad_1234", "grt_with space", "grt_" + strings.Repeat("a", 125)} {
		if v1.IsValidGrantID(bad) {
			t.Fatalf("expected invalid grantId %q to be rejected", bad)
		}
	}

	if len(fx.FrameSamples) != 4 {
		t.Fatalf("expected 4 frameSamples in symmetric_unbind.json, got %d", len(fx.FrameSamples))
	}
	for _, sample := range fx.FrameSamples {
		t.Run(sample.Name, func(t *testing.T) {
			wire, err := hex.DecodeString(sample.WireHex)
			if err != nil {
				t.Fatalf("decode wireHex: %v", err)
			}
			decoded, err := v1.DecodeFrame(wire)
			if err != nil {
				t.Fatalf("DecodeFrame: %v", err)
			}
			if decoded.Version != sample.Version ||
				decoded.Type != v1.FrameType(sample.Type) ||
				decoded.StreamID != sample.StreamID ||
				decoded.Flags != sample.Flags {
				t.Fatalf("decoded header mismatch: got=%+v want=%+v", decoded, sample)
			}
			if gotHeader := hex.EncodeToString(wire[:v1.HeaderSizeBytes]); gotHeader != sample.HeaderHex {
				t.Fatalf("headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHeader)
			}

			var typedReencoded []byte
			switch decoded.Type {
			case v1.FrameGrantSelfRevoke:
				p, err := v1.DecodeJSONPayload[v1.GrantSelfRevokePayload](decoded)
				if err != nil {
					t.Fatalf("decode GrantSelfRevokePayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode GrantSelfRevokePayload: %v", err)
				}
			case v1.FrameGrantSelfRevokeResult:
				p, err := v1.DecodeJSONPayload[v1.GrantSelfRevokeResultPayload](decoded)
				if err != nil {
					t.Fatalf("decode GrantSelfRevokeResultPayload: %v", err)
				}
				typedReencoded, err = v1.EncodeJSONFrame(decoded.Type, decoded.StreamID, decoded.Flags, p)
				if err != nil {
					t.Fatalf("reencode GrantSelfRevokeResultPayload: %v", err)
				}
			default:
				t.Fatalf("unexpected frame type %d in symmetric_unbind.json", decoded.Type)
			}

			if gotHeader := hex.EncodeToString(typedReencoded[:v1.HeaderSizeBytes]); gotHeader != sample.HeaderHex {
				t.Fatalf("reencoded headerHex mismatch: want=%s got=%s", sample.HeaderHex, gotHeader)
			}
			var wantObj, gotObj any
			if err := json.Unmarshal(sample.Payload, &wantObj); err != nil {
				t.Fatalf("unmarshal sample payload: %v", err)
			}
			if err := json.Unmarshal(typedReencoded[v1.HeaderSizeBytes:], &gotObj); err != nil {
				t.Fatalf("unmarshal reencoded payload: %v", err)
			}
			if !reflect.DeepEqual(wantObj, gotObj) {
				t.Fatalf("typed JSON round-trip mismatch:\nwant=%#v\ngot =%#v", wantObj, gotObj)
			}
		})
	}

	if fx.HTTPSamples.Method != "POST" || fx.HTTPSamples.Path != "/v1/auth/revoke" {
		t.Fatalf("unexpected httpSamples endpoint: %s %s", fx.HTTPSamples.Method, fx.HTTPSamples.Path)
	}
	var httpReq v1.SelfRevokeRequest
	if err := json.Unmarshal(fx.HTTPSamples.Request, &httpReq); err != nil {
		t.Fatalf("unmarshal httpSamples.request: %v", err)
	}
	if httpReq.AgentID != vec.AgentID || httpReq.ClientDeviceID != vec.ClientDeviceID || httpReq.GrantID != vec.GrantID {
		t.Fatalf("httpSamples.request mismatch: %+v", httpReq)
	}
	for _, key := range []string{"ok", "alreadyRevoked"} {
		sample, ok := fx.HTTPSamples.Responses[key]
		if !ok || sample.Status != 200 {
			t.Fatalf("expected 200 response sample %q", key)
		}
		var resp v1.SelfRevokeResponse
		if err := json.Unmarshal(sample.Body, &resp); err != nil {
			t.Fatalf("unmarshal response sample %q: %v", key, err)
		}
		reencoded, err := json.Marshal(resp)
		if err != nil {
			t.Fatalf("marshal response sample %q: %v", key, err)
		}
		var wantObj, gotObj any
		_ = json.Unmarshal(sample.Body, &wantObj)
		_ = json.Unmarshal(reencoded, &gotObj)
		if !reflect.DeepEqual(wantObj, gotObj) {
			t.Fatalf("httpSamples.responses[%s] mismatch:\nwant=%#v\ngot =%#v", key, wantObj, gotObj)
		}
	}
}
