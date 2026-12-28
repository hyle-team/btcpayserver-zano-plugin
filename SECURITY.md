# Security Policy

## Supported Versions

We currently support the following versions of the Zano plugin for BTCPayServer:

| Version | Supported   |
|---------|-------------|
| 1.2.x   | ✅ Yes       |
| older   | ❌ No        |

## Reporting a Vulnerability

If you discover a security vulnerability, we strongly encourage responsible disclosure.

Please **do not** create public GitHub issues or pull requests for security-related matters.

Instead, report it privately to the Zano team:

- Open a ticket on https://zano.org/support and start the subject with "Security: BTCPay plugin".

The team answers by email, so the report stays private as long as you do not mention it in the community chats that the same page links to.

Include as much information as possible:
- Vulnerability description
- Affected version(s)
- Reproduction steps or proof-of-concept
- Impact assessment

We aim to respond within **3 days** and will coordinate disclosure once a fix is available.

## Security Best Practices

When contributing code, please follow these security practices:
- Validate and sanitize all external inputs
- Avoid using deprecated or insecure libraries
- Do not hardcode credentials or secrets
