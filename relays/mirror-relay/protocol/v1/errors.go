package v1

import (
	"encoding/json"
	"net/http"
	"regexp"
)

const (
	AgentIDPattern        = `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`
	ClientDeviceIDPattern = `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`
)

var (
	AgentIDRegex        = regexp.MustCompile(AgentIDPattern)
	ClientDeviceIDRegex = regexp.MustCompile(ClientDeviceIDPattern)
)

func IsValidAgentID(id string) bool {
	return AgentIDRegex.MatchString(id)
}

func IsValidClientDeviceID(id string) bool {
	return ClientDeviceIDRegex.MatchString(id)
}

func IsValidSignal(signal string) bool {
	switch signal {
	case "SIGINT", "SIGTERM", "SIGKILL":
		return true
	default:
		return false
	}
}

type ErrorCode string

const (
	CodeAuthFailed             ErrorCode = "auth_failed"
	CodeCallerAuthFailed       ErrorCode = "caller_auth_failed"
	CodeAgentOffline           ErrorCode = "agent_offline"
	CodeInvalidAgentID         ErrorCode = "invalid_agent_id"
	CodeInvalidRequest         ErrorCode = "invalid_request"
	CodeMaxStreamsReached      ErrorCode = "max_streams_reached"
	CodeExecStartFailed        ErrorCode = "exec_start_failed"
	CodeStreamOverflow         ErrorCode = "stream_overflow"
	CodeTunnelDisconnected     ErrorCode = "tunnel_disconnected"
	CodeUnauthorized           ErrorCode = "unauthorized"
	CodeInternalError          ErrorCode = "internal_error"
	CodeDeviceNotTrusted       ErrorCode = "device_not_trusted"
	CodeDeviceRevoked          ErrorCode = "device_revoked"
	CodeInvalidDeviceAuth      ErrorCode = "invalid_device_auth"
	CodeInvalidDeviceSignature ErrorCode = "invalid_device_signature"
	CodeChallengeExpired       ErrorCode = "challenge_expired"
	CodeDeviceTokenExpired     ErrorCode = "device_token_expired"
	CodePairingExpired         ErrorCode = "pairing_expired"
	CodePairingRejected        ErrorCode = "pairing_rejected"
	CodePairingRateLimited     ErrorCode = "pairing_rate_limited"
	CodePolicyDenied           ErrorCode = "policy_denied"
	CodeE2EERequired           ErrorCode = "e2ee_required"
	CodeE2EEHandshakeFailed    ErrorCode = "e2ee_handshake_failed"
	CodeJobNotFound            ErrorCode = "job_not_found"
	CodeJoinCodeInvalid        ErrorCode = "join_code_invalid"
	ErrCodeJoinCodeInvalid     ErrorCode = CodeJoinCodeInvalid
	CodeFileNotFound           ErrorCode = "file_not_found"
	CodeFileExists             ErrorCode = "file_exists"
	CodeIsDirectory            ErrorCode = "is_directory"
	CodePathDenied             ErrorCode = "path_denied"
	CodeFileTooLarge           ErrorCode = "file_too_large"
	CodeInsufficientSpace      ErrorCode = "insufficient_space"
	CodeChecksumMismatch       ErrorCode = "checksum_mismatch"
	CodeTransferAborted        ErrorCode = "transfer_aborted"
	CodeTransferTimeout        ErrorCode = "transfer_timeout"
)

func AllErrorCodes() []ErrorCode {
	return []ErrorCode{
		CodeAuthFailed,
		CodeCallerAuthFailed,
		CodeAgentOffline,
		CodeInvalidAgentID,
		CodeInvalidRequest,
		CodeMaxStreamsReached,
		CodeExecStartFailed,
		CodeStreamOverflow,
		CodeTunnelDisconnected,
		CodeUnauthorized,
		CodeInternalError,
		CodeDeviceNotTrusted,
		CodeDeviceRevoked,
		CodeInvalidDeviceAuth,
		CodeInvalidDeviceSignature,
		CodeChallengeExpired,
		CodeDeviceTokenExpired,
		CodePairingExpired,
		CodePairingRejected,
		CodePairingRateLimited,
		CodePolicyDenied,
		CodeE2EERequired,
		CodeE2EEHandshakeFailed,
		CodeJobNotFound,
	}
}

func FileTransferErrorCodes() []ErrorCode {
	return []ErrorCode{
		CodeFileNotFound,
		CodeFileExists,
		CodeIsDirectory,
		CodePathDenied,
		CodeFileTooLarge,
		CodeInsufficientSpace,
		CodeChecksumMismatch,
		CodeTransferAborted,
		CodeTransferTimeout,
	}
}

type ErrorResponse struct {
	Code    ErrorCode `json:"code"`
	Message string    `json:"message"`
}

func WriteJSONError(w http.ResponseWriter, status int, code ErrorCode, message string) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(ErrorResponse{
		Code:    code,
		Message: message,
	})
}
