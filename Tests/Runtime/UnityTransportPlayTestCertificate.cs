#if NUCLEUS_UNITY_TRANSPORT
namespace Nucleus.Integrations.UnityTransport.Tests
{
    /// <summary>
    /// A self-signed certificate and its private key for the play mode tests, valid for <c>localhost</c> only.
    /// </summary>
    /// <remarks>
    /// TEST ONLY. The private key is public in this repository, so it protects nothing: never use it outside these tests. Made with
    /// <c>openssl req -x509 -newkey rsa:2048 -nodes -days 36500 -subj /CN=localhost</c>.
    /// </remarks>
    public static class UnityTransportPlayTestCertificate
    {
        /// <summary>
        /// The common name the certificate carries.
        /// </summary>
        public const string CommonName = "localhost";
        /// <summary>
        /// A common name the certificate does not carry, which a client refuses the server for.
        /// </summary>
        public const string WrongCommonName = "not-the-server.invalid";
        /// <summary>
        /// The certificate in PEM format.
        /// </summary>
        public const string CertificatePem = @"-----BEGIN CERTIFICATE-----
MIIDCzCCAfOgAwIBAgIUB5ecnHL/y/ge/o56U9GQLSmNjTMwDQYJKoZIhvcNAQEL
BQAwFDESMBAGA1UEAwwJbG9jYWxob3N0MCAXDTI2MTExODA5MTkzM1oYDzIxMjYx
MDI1MDkxOTMzWjAUMRIwEAYDVQQDDAlsb2NhbGhvc3QwggEiMA0GCSqGSIb3DQEB
AQUAA4IBDwAwggEKAoIBAQDDAgGl9GtSqpPF/T9PDosYtEIosu2TEnq6xYQrarOC
lkDrk7eGmgWKa5wahJpNlThd2uIc04oEG4b7ZE6sG8KWSshkXtSu9i5vXECKnZTQ
mK+AmDt8xBODcosJwzNvbFHlDwDeAzOtsh+cKvHpEAj3q07r8iLtnQJ9IYszPGd4
iN8Zqb7PVYICFIr2paBQdE/Ok8gT+mDK3ohyEKqmQgVfJFzKAImvYsW14/E7BWlP
FJtXy4pqOwZ3u6fWlPgFg/yvCTH3hZEq4rBfvghd6rsHQEhqztcu8HgpH8GntxIn
i61wk5t0lIlQTPrjrTD8FW9a/AguDOanFcCg5G8FGPSFAgMBAAGjUzBRMB0GA1Ud
DgQWBBTTMc527UbJX9az4FuzbosoL9MYZzAfBgNVHSMEGDAWgBTTMc527UbJX9az
4FuzbosoL9MYZzAPBgNVHRMBAf8EBTADAQH/MA0GCSqGSIb3DQEBCwUAA4IBAQC7
AvS2VteGpEUA4D6pBKlm3A7s7/azzAcmw4ksawj9OY/uznJrvL+fmdz8UcK/PYnB
66LawnRgeNwsIF5Do6Qk/vB4Epl6jRWos46hRMFzBNexm9IfPU3qB1SS05kpgjr8
QDI8RIhW/1EllQ2PtBoAoV9euq/0okrvZ2x0toxoUBhDbuUGggPOgtEpkFLSROJq
VkvS5X2lfae8/JusbDMSV80YxrcMpKxmM1qSota7fOvkIOF1Px0poMfR9X1hov6n
d1tlc7w4Vm2XvJvru5V2GIGolBLG6Hpmr+6In1ekcczgfjJex/4he0YATBnOFl1Y
n9+c1zpfb90TgctR1Ihr
-----END CERTIFICATE-----
";
        /// <summary>
        /// The private key of <see cref="CertificatePem"/> in PEM format. TEST ONLY.
        /// </summary>
        public const string PrivateKeyPem = @"-----BEGIN PRIVATE KEY-----
MIIEvgIBADANBgkqhkiG9w0BAQEFAASCBKgwggSkAgEAAoIBAQDDAgGl9GtSqpPF
/T9PDosYtEIosu2TEnq6xYQrarOClkDrk7eGmgWKa5wahJpNlThd2uIc04oEG4b7
ZE6sG8KWSshkXtSu9i5vXECKnZTQmK+AmDt8xBODcosJwzNvbFHlDwDeAzOtsh+c
KvHpEAj3q07r8iLtnQJ9IYszPGd4iN8Zqb7PVYICFIr2paBQdE/Ok8gT+mDK3ohy
EKqmQgVfJFzKAImvYsW14/E7BWlPFJtXy4pqOwZ3u6fWlPgFg/yvCTH3hZEq4rBf
vghd6rsHQEhqztcu8HgpH8GntxIni61wk5t0lIlQTPrjrTD8FW9a/AguDOanFcCg
5G8FGPSFAgMBAAECggEAGvZ8jtsoObJfI0l8RuyOW/iUizcONT8hXBCyUSR8NIqc
6FWw0voZ2QU+/MWn5iFDPWrlx7GSDDZYKAs6+34NHiWx5nrcMmLUkc4yGFhoep0Z
6xBhbUNZJVwhkFR+mKHkAuVbq9bKfvI5f6jKcPyoGMKFc4czwCHs9as9KXTpI5ef
SUGUF8Xun7Nlr9Lc0wn7bC89e59DRfr23E+R07Hj/VlRD0ad4hLMfbQ/XrNbjX5X
anP3EaJubX7fMlpihFulfnX+kyFrvy1NQ88E2wMl6AiHEXPQhg7S/IEo0lSMmtXW
f8kXU/EX6tJTQKJmEMpN1yw9lqBeZI1BzQiFg8OwEQKBgQDsyKVZB1W7+/dOUQc7
RZjlEnKE2T+RD4UBLtJ9y0tvJbLDbaN1NRIExNyJpa4BWjwi044CWGP+1OrcfEqD
cpKzkB8wukmFkXPgACOXz057ME5gWSNBh1eGGCEIxZ7hw3dk8Llj0KLWG7TA32Bb
Abu7WRVzMEK/fn3WpbMsIaf5vQKBgQDS1W9uqAguZRhEkLJ6LV8j4CySk8ynuJMJ
4A3gJTOloPZa3bjD8Rt/e6M8ujs32Tf9xSMdqHK4tCOtsk5F4beHo1fCr+SYufaF
a1yp0l8H6S7ewsDYLRqMLr1W2eQfoIK1XNisqCCoZtU4I6QK0Rtntxa3Cb3AA9WI
0QSjCLL+aQKBgQDU7k67M/xmU1z/IaDGLX0kKqWvUAp48aLjAG8rzoCkkBsk4ViI
E1SD02Cbq9FByBqiGurusvwhculNo7wCXysLrQRPdoadRcMVYiqf3z4tS7B/tkkd
KY+Mt/AlCkoprfSVYmDlIP7+WeX/OCFXVcSz4pWGg5TSzfZt646nlhCPZQKBgQCc
b+pC/UM0yaZ8GbGUnl3dzNTF3g0Y1gekaC9jhbcQyqKBQct6+EgjC6ZPxQ9znSXC
kqg/tWGKU3+1vnv9tkHrzvOrbb/84t9cmBEloQcKY6d3eqKExNLR+UxcSUjPftX9
pGrRkd7JlaPYB/oMXKQtDNk572xwMWgcIJuELUxDIQKBgESdLfI4z2wx9ctyz9NB
IGJx+EeCPOoxn3BJlKTYyNwHEChs6E0JmydiQyvDqSMaQ6d/9o+Baktj58DKWfjj
7OXFpOEK0L2UHibr5BMHQzghhGr3kCjqh9GS70I0iTIrWtb/Oab5Py+FET1kRuXB
gRbwIAYjEdNzx9G2+qzxwrJI
-----END PRIVATE KEY-----
";
    }
}
#endif
