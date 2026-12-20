# TLS certificate expiring or expired

Topic: tls
Tags: tls, ssl, certificate, https, expiry, handshake, nginx

## Symptoms
- Clients report certificate errors or failed handshakes.
- Monitoring warns that a certificate expires in less than 7 days.

## Diagnosis
- Check the expiry date: `echo | openssl s_client -connect <host>:443 2>/dev/null | openssl x509 -noout -enddate`
- Check the renewal job logs (for example certbot).

## Mitigation
- Renew the certificate: `certbot renew --cert-name <host>`
- Reload the web server without downtime: `nginx -t && nginx -s reload`

## Rollback
- Keep the previous certificate files and switch back if the new chain is broken.

## Verification
- Confirm the new expiry date with openssl.
- Confirm external HTTPS checks are green.
