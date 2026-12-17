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
	DefaultRelayRepo                    = "leoninew/dotrack-mirror"
)

const (
	FlagNone   uint16 = 0x0000
	FlagFin    uint16 = 0x0001
	FlagBinary uint16 = 0x0002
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
	FrameAuthHello    FrameType = 1
	FrameAuthOK       FrameType = 2
	FrameAuthError    FrameType = 3
	FramePing         FrameType = 4
	FramePong         FrameType = 5
	FrameExecOpen     FrameType = 20
	FrameExecStarted  FrameType = 21
	FrameStdinData    FrameType = 22
	FrameStdoutData   FrameType = 23
	FrameStderrData   FrameType = 24
	FrameExecSignal   FrameType = 25
	FrameExecExit     FrameType = 26
	FrameStreamWindow FrameType = 40
	FrameStreamReset  FrameType = 41
)

func IsValidFrameType(ft FrameType) bool {
	switch ft {
	case FrameAuthHello, FrameAuthOK, FrameAuthError, FramePing, FramePong,
		FrameExecOpen, FrameExecStarted, FrameStdinData, FrameStdoutData, FrameStderrData,
		FrameExecSignal, FrameExecExit,
		FrameStreamWindow, FrameStreamReset:
		return true
	default:
		return false
	}
}

// IsControlPriority returns true when a frame must preempt the data queue.
// Per mirror-v1 SPEC.md section 3: streamId == 0 control frames plus
// EXEC_SIGNAL, STREAM_WINDOW and STREAM_RESET always use the control queue.
func IsControlPriority(ft FrameType, streamID uint32) bool {
	if streamID == 0 {
		return true
	}
	switch ft {
	case FrameAuthHello, FrameAuthOK, FrameAuthError, FramePing, FramePong,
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
	AgentID         string `json:"agentId"`
	AgentSecret     string `json:"agentSecret"`
	OS              string `json:"os,omitempty"`
	Arch            string `json:"arch,omitempty"`
	Hostname        string `json:"hostname,omitempty"`
	WorkDir         string `json:"workDir,omitempty"`
	AgentVersion    string `json:"agentVersion,omitempty"`
	ProtocolVersion int    `json:"protocolVersion,omitempty"`
}

type AuthOKPayload struct {
	AgentID              string `json:"agentId"`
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
	AgentID     string            `json:"agentId"`
	RequestID   string            `json:"requestId"`
	CallerToken string            `json:"callerToken,omitempty"`
	Argv        []string          `json:"argv"`
	Shell       bool              `json:"shell"`
	Cwd         string            `json:"cwd,omitempty"`
	Env         map[string]string `json:"env,omitempty"`
	TimeoutSec  int               `json:"timeoutSec,omitempty"`
	HasStdin    bool              `json:"hasStdin"`
}

type ExecStartedPayload struct {
	RequestID string `json:"requestId"`
	PID       int    `json:"pid"`
	StartedAt string `json:"startedAt"`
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
