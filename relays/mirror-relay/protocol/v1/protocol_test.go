package v1_test

import (
	"bytes"
	"crypto/ed25519"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"testing"

	v1 "github.com/leoninew/dotrack-mirror/relays/mirror-relay/protocol/v1"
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
		"none":   v1.FlagNone,
		"fin":    v1.FlagFin,
		"binary": v1.FlagBinary,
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
		"pairRequest":               v1.FramePairRequest,
		"pairDecision":              v1.FramePairDecision,
		"grantRevoked":              v1.FrameGrantRevoked,
		"grantRevokedAck":           v1.FrameGrantRevokedAck,
		"deviceAuthChallenge":       v1.FrameDeviceAuthChallenge,
		"deviceAuthChallengeResult": v1.FrameDeviceAuthChallengeResult,
		"deviceAuthExchange":        v1.FrameDeviceAuthExchange,
		"deviceAuthExchangeResult":  v1.FrameDeviceAuthExchangeResult,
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
