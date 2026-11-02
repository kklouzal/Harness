//! The companion's HTTPS routes over one fresh, fully verified connection per request (spec 8.3).
//! Redirects are never followed. Response sizes are bounded before they are buffered.
use crate::failure::{Failure, codes};
use crate::registration::check_origin;
use crate::tls::{self, ClientIdentity, PresentedCert, TrustSource};
use http::{Method, Request, StatusCode, header};
use http_body_util::{BodyExt, Full};
use hyper::body::{Bytes, Incoming};
use hyper_util::rt::TokioIo;
use serde::Serialize;
use serde::de::DeserializeOwned;
use std::time::Duration;

pub const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);
const JSON_RESPONSE_BYTES: usize = 1024 * 1024;

#[derive(Debug, serde::Deserialize)]
struct ApiErrorBody {
    code: String,
    #[serde(default)]
    message: String,
    #[serde(default)]
    retryable: bool,
}

pub struct Response {
    pub status: StatusCode,
    pub headers: http::HeaderMap,
    pub body: Incoming,
    pub server_cert: Option<PresentedCert>,
}

pub struct HttpClient {
    pub trust: TrustSource,
}

impl HttpClient {
    async fn send(&self, base: &str, method: Method, path_and_query: &str, body: Vec<u8>, identity: Option<&ClientIdentity>, range_from: Option<u64>) -> Result<Response, Failure> {
        let origin = check_origin(base, "https").map_err(|e| Failure::new(codes::SETUP_INVALID, e))?;
        let (config, seen) = tls::client_config(&self.trust, identity)?;
        let stream = tls::connect(&origin.host, origin.port, config, REQUEST_TIMEOUT).await?;
        let (mut sender, connection) = hyper::client::conn::http1::handshake(TokioIo::new(stream))
            .await
            .map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("HTTP handshake: {e}")))?;
        // The connection driver ends with the response body or when the sender drops.
        tokio::spawn(async move {
            let _ = connection.await;
        });
        let mut request = Request::builder().method(method).uri(path_and_query).header(header::HOST, origin.authority).header(header::ACCEPT, "application/json");
        if !body.is_empty() {
            request = request.header(header::CONTENT_TYPE, "application/json");
        }
        if let Some(from) = range_from {
            request = request.header(header::RANGE, format!("bytes={from}-"));
        }
        let request = request.body(Full::new(Bytes::from(body))).map_err(|e| Failure::new(codes::SETUP_INVALID, e.to_string()))?;
        let response = tokio::time::timeout(REQUEST_TIMEOUT, sender.send_request(request))
            .await
            .map_err(|_| Failure::retryable(codes::SERVER_UNREACHABLE, "The server did not answer in time."))?
            .map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("Request failed: {e}")))?;
        let (parts, body) = response.into_parts();
        Ok(Response { status: parts.status, headers: parts.headers, body, server_cert: seen.get() })
    }

    pub async fn post_json<T: Serialize, R: DeserializeOwned>(&self, base: &str, path: &str, payload: &T, identity: Option<&ClientIdentity>) -> Result<R, Failure> {
        let body = serde_json::to_vec(payload).map_err(|e| Failure::new(codes::SETUP_INVALID, e.to_string()))?;
        let response = self.send(base, Method::POST, path, body, identity, None).await?;
        read_json(response).await
    }

    pub async fn post_empty<T: Serialize>(&self, base: &str, path: &str, payload: &T, identity: Option<&ClientIdentity>) -> Result<(), Failure> {
        let body = serde_json::to_vec(payload).map_err(|e| Failure::new(codes::SETUP_INVALID, e.to_string()))?;
        let response = self.send(base, Method::POST, path, body, identity, None).await?;
        if response.status.is_success() {
            return Ok(());
        }
        Err(error_from(response).await)
    }

    pub async fn get_json<R: DeserializeOwned>(&self, base: &str, path: &str, identity: Option<&ClientIdentity>) -> Result<R, Failure> {
        let response = self.send(base, Method::GET, path, Vec::new(), identity, None).await?;
        read_json(response).await
    }

    /// Exact bytes of a response, bounded; for a document that is written to the spool unchanged.
    pub async fn get_bytes(&self, base: &str, path: &str, limit: usize) -> Result<Vec<u8>, Failure> {
        let response = self.send(base, Method::GET, path, Vec::new(), None, None).await?;
        if !response.status.is_success() {
            return Err(error_from(response).await);
        }
        read_bounded(response.body, limit).await
    }

    pub async fn get_range(&self, base: &str, path: &str, identity: Option<&ClientIdentity>, range_from: Option<u64>) -> Result<Response, Failure> {
        self.send(base, Method::GET, path, Vec::new(), identity, range_from).await
    }
}

async fn read_bounded(mut body: Incoming, limit: usize) -> Result<Vec<u8>, Failure> {
    let mut out = Vec::new();
    loop {
        let frame = tokio::time::timeout(REQUEST_TIMEOUT, body.frame())
            .await
            .map_err(|_| Failure::retryable(codes::SERVER_UNREACHABLE, "The server stopped responding."))?;
        let Some(frame) = frame else { return Ok(out) };
        let frame = frame.map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("Reading the response failed: {e}")))?;
        if let Ok(data) = frame.into_data() {
            if out.len() + data.len() > limit {
                return Err(Failure::retryable(codes::SERVER_UNREACHABLE, "The server's response is larger than allowed."));
            }
            out.extend_from_slice(&data);
        }
    }
}

async fn read_json<R: DeserializeOwned>(response: Response) -> Result<R, Failure> {
    if !response.status.is_success() {
        return Err(error_from(response).await);
    }
    let bytes = read_bounded(response.body, JSON_RESPONSE_BYTES).await?;
    serde_json::from_slice(&bytes).map_err(|e| Failure::retryable(codes::SERVER_UNREACHABLE, format!("The server's response does not parse: {e}")))
}

/// An error body names a stable code. Anything else (a proxy page, an older release) is an outage.
pub async fn error_from(response: Response) -> Failure {
    let status = response.status;
    match read_bounded(response.body, 64 * 1024).await {
        Ok(bytes) => parse_error_body(status, &bytes),
        Err(e) => e,
    }
}

pub fn parse_error_body(status: StatusCode, bytes: &[u8]) -> Failure {
    match serde_json::from_slice::<ApiErrorBody>(bytes) {
        Ok(body) if !body.code.is_empty() => Failure { code: body.code.chars().take(64).collect(), message: body.message.chars().take(1000).collect(), retryable: body.retryable },
        _ => Failure::retryable(codes::SERVER_UNREACHABLE, format!("The server answered HTTP {} without a Harness error.", status.as_u16())),
    }
}
