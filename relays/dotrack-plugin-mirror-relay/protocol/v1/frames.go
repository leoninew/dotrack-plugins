package v1

import (
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"time"
)

const (
	Version                       uint8 = 1
	HeaderSizeBytes                     = 8
	MaxChunkBytes                       = 65536
	StreamWindowBytes                   = 524288
	WindowReplenishThresholdBytes       = 262144
	MaxConcurrentStreams                = 64
	MaxWSMessageSize                    = 1048576
	HeartbeatIntervalSeconds            = 20
	HeartbeatTimeoutSeconds             = 10
	HeartbeatInterval                   = HeartbeatIntervalSeconds * time.Second
	HeartbeatTimeout                    = HeartbeatTimeoutSeconds * time.Second
	DefaultRelayRepo                    = "leoninew/dotrack-plugins"
	DefaultRelayTagPrefix               = "mirror-relay-v"
)

const (
	FlagNone      uint16 = 0x0000
	FlagFin       uint16 = 0x0001
	FlagBinary    uint16 = 0x0002
	FlagEncrypted uint16 = 0x0004
)

const (
	ExitSuccess         = 0
	ExitRuntimeError    = 1
	ExitUsageError      = 2
	ExitCommandNotFound = 127
	ExitCancelled       = 130
	ExitTransportError  = 255
)

type FrameType uint8

const (
	FrameAuthHello                 FrameType = 1
	FrameAuthOK                    FrameType = 2
	FrameAuthError                 FrameType = 3
	FramePing                      FrameType = 4
	FramePong                      FrameType = 5
	FrameAuthChallenge             FrameType = 6
	FrameAuthResponse              FrameType = 7
	FrameGrantSelfRevoke           FrameType = 8
	FrameGrantSelfRevokeResult     FrameType = 9
	FramePairRequest               FrameType = 10
	FramePairDecision              FrameType = 11
	FrameGrantRevoked              FrameType = 12
	FrameGrantRevokedAck           FrameType = 13
	FrameDeviceAuthChallenge       FrameType = 14
	FrameDeviceAuthChallengeResult FrameType = 15
	FrameDeviceAuthExchange        FrameType = 16
	FrameDeviceAuthExchangeResult  FrameType = 17
	FrameJobControl                FrameType = 18
	FrameJobControlResult          FrameType = 19
	FrameExecOpen                  FrameType = 20
	FrameExecStarted               FrameType = 21
	FrameStdinData                 FrameType = 22
	FrameStdoutData                FrameType = 23
	FrameStderrData                FrameType = 24
	FrameExecSignal                FrameType = 25
	FrameExecExit                  FrameType = 26
	FrameFileOpen                  FrameType = 30
	FrameFileReady                 FrameType = 31
	FrameFileChunk                 FrameType = 32
	FrameFileDone                  FrameType = 33
	FrameStreamWindow              FrameType = 40
	FrameStreamReset               FrameType = 41
)

func IsValidFrameType(ft FrameType) bool {
	switch ft {
	case FrameAuthHello, FrameAuthOK, FrameAuthError, FramePing, FramePong,
		FrameAuthChallenge, FrameAuthResponse,
		FrameGrantSelfRevoke, FrameGrantSelfRevokeResult,
		FramePairRequest, FramePairDecision, FrameGrantRevoked, FrameGrantRevokedAck,
		FrameDeviceAuthChallenge, FrameDeviceAuthChallengeResult,
		FrameDeviceAuthExchange, FrameDeviceAuthExchangeResult,
		FrameJobControl, FrameJobControlResult,
		FrameExecOpen, FrameExecStarted, FrameStdinData, FrameStdoutData, FrameStderrData,
		FrameExecSignal, FrameExecExit,
		FrameFileOpen, FrameFileReady, FrameFileChunk, FrameFileDone,
		FrameStreamWindow, FrameStreamReset:
		return true
	default:
		return false
	}
}

// IsControlPriority returns true when a frame must preempt the data queue.
// Per mirror-v1 SPEC.md section 3: all streamId == 0 control frames (AUTH_*,
// PING/PONG, GRANT_SELF_REVOKE*, PAIR_*, GRANT_REVOKED*, DEVICE_AUTH_*,
// JOB_CONTROL*) plus EXEC_SIGNAL, STREAM_WINDOW and STREAM_RESET always use
// the control queue.
func IsControlPriority(ft FrameType, streamID uint32) bool {
	if streamID == 0 {
		return true
	}
	switch ft {
	case FrameAuthHello, FrameAuthOK, FrameAuthError, FramePing, FramePong,
		FrameAuthChallenge, FrameAuthResponse,
		FrameGrantSelfRevoke, FrameGrantSelfRevokeResult,
		FramePairRequest, FramePairDecision, FrameGrantRevoked, FrameGrantRevokedAck,
		FrameDeviceAuthChallenge, FrameDeviceAuthChallengeResult,
		FrameDeviceAuthExchange, FrameDeviceAuthExchangeResult,
		FrameJobControl, FrameJobControlResult,
		FrameExecSignal, FrameStreamWindow, FrameStreamReset:
		return true
	default:
		return false
	}
}

var (
	ErrFrameTooShort      = errors.New("protocol v1: frame shorter than 8 bytes")
	ErrUnsupportedVersion = errors.New("protocol v1: unsupported frame version")
	ErrUnknownFrameType   = errors.New("protocol v1: unknown frame type")
)

type Frame struct {
	Version  uint8
	Type     FrameType
	StreamID uint32
	Flags    uint16
	Payload  []byte
}

func (f Frame) IsFin() bool {
	return (f.Flags & FlagFin) != 0
}

func (f Frame) IsBinary() bool {
	return (f.Flags & FlagBinary) != 0
}

func (f Frame) IsEncrypted() bool {
	return (f.Flags & FlagEncrypted) != 0
}

func EncodeFrame(frameType FrameType, streamID uint32, flags uint16, payload []byte) ([]byte, error) {
	if !IsValidFrameType(frameType) {
		return nil, fmt.Errorf("%w: %d", ErrUnknownFrameType, frameType)
	}
	out := make([]byte, HeaderSizeBytes+len(payload))
	out[0] = Version
	out[1] = uint8(frameType)
	binary.BigEndian.PutUint32(out[2:6], streamID)
	binary.BigEndian.PutUint16(out[6:8], flags)
	copy(out[HeaderSizeBytes:], payload)
	return out, nil
}

func EncodeJSONFrame(frameType FrameType, streamID uint32, flags uint16, payload any) ([]byte, error) {
	raw, err := json.Marshal(payload)
	if err != nil {
		return nil, fmt.Errorf("protocol v1: marshal json payload: %w", err)
	}
	return EncodeFrame(frameType, streamID, flags, raw)
}

func DecodeFrame(raw []byte) (Frame, error) {
	if len(raw) < HeaderSizeBytes {
		return Frame{}, ErrFrameTooShort
	}
	version := raw[0]
	if version != Version {
		return Frame{}, fmt.Errorf("%w: %d", ErrUnsupportedVersion, version)
	}
	ft := FrameType(raw[1])
	if !IsValidFrameType(ft) {
		return Frame{}, fmt.Errorf("%w: %d", ErrUnknownFrameType, raw[1])
	}
	streamID := binary.BigEndian.Uint32(raw[2:6])
	flags := binary.BigEndian.Uint16(raw[6:8])
	payload := make([]byte, len(raw)-HeaderSizeBytes)
	copy(payload, raw[HeaderSizeBytes:])
	return Frame{
		Version:  version,
		Type:     ft,
		StreamID: streamID,
		Flags:    flags,
		Payload:  payload,
	}, nil
}

func DecodeJSONPayload[T any](frame Frame) (T, error) {
	var out T
	if err := json.Unmarshal(frame.Payload, &out); err != nil {
		return out, fmt.Errorf("protocol v1: unmarshal payload for type %d: %w", frame.Type, err)
	}
	return out, nil
}

type AuthHelloPayload struct {
	AgentID         string                    `json:"agentId"`
	DeviceID        string                    `json:"deviceId"`
	KeyAlgorithm    string                    `json:"keyAlgorithm"`
	PublicKey       string                    `json:"publicKey"`
	OS              string                    `json:"os,omitempty"`
	Arch            string                    `json:"arch,omitempty"`
	Hostname        string                    `json:"hostname,omitempty"`
	WorkDir         string                    `json:"workDir,omitempty"`
	AgentVersion    string                    `json:"agentVersion,omitempty"`
	ProtocolVersion int                       `json:"protocolVersion,omitempty"`
	Tags            []string                  `json:"tags,omitempty"`
	Capabilities    *AgentCapabilitiesPayload `json:"capabilities,omitempty"`
}

type AuthChallengePayload struct {
	ChallengeID string `json:"challengeId"`
	Nonce       string `json:"nonce"`
	ExpiresAt   string `json:"expiresAt"`
}

type AuthResponsePayload struct {
	ChallengeID string `json:"challengeId"`
	Signature   string `json:"signature"`
}

type AuthOKPayload struct {
	AgentID              string `json:"agentId"`
	DeviceID             string `json:"deviceId,omitempty"`
	Fingerprint          string `json:"fingerprint,omitempty"`
	Generation           uint64 `json:"generation"`
	HeartbeatIntervalSec int    `json:"heartbeatIntervalSec"`
	HeartbeatTimeoutSec  int    `json:"heartbeatTimeoutSec"`
	StreamWindowBytes    int    `json:"streamWindowBytes"`
	MaxChunkBytes        int    `json:"maxChunkBytes"`
}

type AuthErrorPayload struct {
	Code    string `json:"code"`
	Message string `json:"message,omitempty"`
}

type PingProbePayload struct {
	AgentID    string `json:"agentId,omitempty"`
	ClientTsMs int64  `json:"clientTsMs,omitempty"`
}

type PongProbePayload struct {
	AgentID     string `json:"agentId"`
	AgentOnline bool   `json:"agentOnline"`
	Generation  uint64 `json:"generation"`
	RelayRttMs  int64  `json:"relayRttMs"`
	ClientTsMs  int64  `json:"clientTsMs,omitempty"`
}

type ExecOpenPayload struct {
	AgentID         string                 `json:"agentId"`
	RequestID       string                 `json:"requestId"`
	CallerToken     string                 `json:"callerToken,omitempty"`
	ClientDeviceID  string                 `json:"clientDeviceId,omitempty"`
	DeviceAuthToken string                 `json:"deviceAuthToken,omitempty"`
	Argv            []string               `json:"argv"`
	Shell           bool                   `json:"shell"`
	Cwd             string                 `json:"cwd,omitempty"`
	Env             map[string]string      `json:"env,omitempty"`
	TimeoutSec      int                    `json:"timeoutSec,omitempty"`
	HasStdin        bool                   `json:"hasStdin"`
	E2EE            *E2EEHandshakePayload  `json:"e2ee,omitempty"`
	Detach          bool                   `json:"detach,omitempty"`
}

type ExecStartedPayload struct {
	RequestID string                `json:"requestId"`
	PID       int                   `json:"pid"`
	StartedAt string                `json:"startedAt"`
	GrantID   string                `json:"grantId,omitempty"`
	E2EE      *E2EEHandshakePayload `json:"e2ee,omitempty"`
	JobID     string                `json:"jobId,omitempty"`
}

type PairRequestPayload struct {
	RequestID           string `json:"requestId"`
	AgentID             string `json:"agentId"`
	DeviceLabel         string `json:"deviceLabel"`
	ConfirmCode         string `json:"confirmCode"`
	ExpiresAt           string `json:"expiresAt"`
	ClientDeviceID      string `json:"clientDeviceId"`
	ClientKeyAlgorithm  string `json:"clientKeyAlgorithm"`
	ClientPublicKey     string `json:"clientPublicKey"`
	ClientFingerprint   string `json:"clientFingerprint"`
	ClientProof         string `json:"clientProof"`
	ClientProofIssuedAt string `json:"clientProofIssuedAt"`
	JoinProof           string `json:"joinProof,omitempty"`
}

type PairDecisionPayload struct {
	RequestID        string `json:"requestId"`
	Approved         bool   `json:"approved"`
	GrantID          string `json:"grantId,omitempty"`
	ClientDeviceID   string `json:"clientDeviceId,omitempty"`
	AgentDeviceID    string `json:"agentDeviceId,omitempty"`
	AgentPublicKey   string `json:"agentPublicKey,omitempty"`
	AgentFingerprint string `json:"agentFingerprint,omitempty"`
	Reason           string `json:"reason,omitempty"`
}

type GrantRevokedPayload struct {
	GrantID        string `json:"grantId"`
	ClientDeviceID string `json:"clientDeviceId,omitempty"`
}

type GrantRevokedAckPayload struct {
	GrantID       string `json:"grantId"`
	ClosedStreams int    `json:"closedStreams"`
}

type GrantSelfRevokePayload struct {
	RequestID      string `json:"requestId"`
	AgentID        string `json:"agentId"`
	ClientDeviceID string `json:"clientDeviceId"`
	GrantID        string `json:"grantId"`
	Timestamp      string `json:"timestamp"`
	Signature      string `json:"signature"`
}

type GrantSelfRevokeResultPayload struct {
	RequestID      string `json:"requestId"`
	OK             bool   `json:"ok"`
	Revoked        *bool  `json:"revoked,omitempty"`
	AlreadyRevoked *bool  `json:"alreadyRevoked,omitempty"`
	GrantID        string `json:"grantId,omitempty"`
	ClosedStreams  *int   `json:"closedStreams,omitempty"`
	ErrorCode      string `json:"errorCode,omitempty"`
	Message        string `json:"message,omitempty"`
}

type DeviceAuthChallengePayload struct {
	RequestID      string `json:"requestId"`
	AgentID        string `json:"agentId"`
	ClientDeviceID string `json:"clientDeviceId"`
}

type DeviceAuthChallengeResultPayload struct {
	RequestID   string `json:"requestId"`
	OK          bool   `json:"ok"`
	ErrorCode   string `json:"errorCode,omitempty"`
	ChallengeID string `json:"challengeId,omitempty"`
	Nonce       string `json:"nonce,omitempty"`
	AgentID     string `json:"agentId,omitempty"`
	ExpiresAt   string `json:"expiresAt,omitempty"`
}

type DeviceAuthExchangePayload struct {
	RequestID      string `json:"requestId"`
	AgentID        string `json:"agentId"`
	ChallengeID    string `json:"challengeId"`
	ClientDeviceID string `json:"clientDeviceId"`
	Signature      string `json:"signature"`
}

type DeviceAuthExchangeResultPayload struct {
	RequestID   string `json:"requestId"`
	OK          bool   `json:"ok"`
	ErrorCode   string `json:"errorCode,omitempty"`
	GrantID     string `json:"grantId,omitempty"`
	DeviceToken string `json:"deviceToken,omitempty"`
	AgentID     string `json:"agentId,omitempty"`
	ExpiresAt   string `json:"expiresAt,omitempty"`
}

type ExecSignalPayload struct {
	Signal string `json:"signal"`
}

type ExecExitPayload struct {
	RequestID  string `json:"requestId"`
	ExitCode   int    `json:"exitCode"`
	TimedOut   bool   `json:"timedOut"`
	Cancelled  bool   `json:"cancelled"`
	DurationMs int64  `json:"durationMs"`
}

type StreamWindowPayload struct {
	DeltaBytes int `json:"deltaBytes"`
}

type StreamResetPayload struct {
	Code   string `json:"code"`
	Reason string `json:"reason,omitempty"`
}
