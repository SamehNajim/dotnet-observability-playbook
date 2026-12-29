# ADR 1: A parent for single messages, links for batches

**Status:** accepted

## Context

A span that handles a message can point to the publisher in two ways. With a parent, both are in one
trace. With a link, the consumer has its own trace and a reference to the other one.

The OpenTelemetry [messaging conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/)
use links by default, because links also work for batches. They allow a parent, as an option, when a span
handles a single message. RabbitMQ.Client 7.3.1 does both by default: the publisher is the parent, and the
span has a link as well.

## Decision

- One message per span: the publisher is the parent. The outbox dispatch does the same with the stored
  context.
- One span for several messages: a new trace, with a link to every message.

## Reasons

- The question here is "what happened to this order?". One trace answers it on one screen.
- Each order has one consumer and little work after it, so traces stay small.
- It is the client's default, so there is no code to maintain.

## Consequences

- A trace is as long as the slowest step, including the time a message waits. Trace duration is not
  request duration.
- The sampling decision made in the API applies to the worker and the consumer too.
- Change this when one event has many consumers, or when messages wait for hours. In RabbitMQ.Client, set
  `UsePublisherAsParent = false` on `ConnectionFactory.TracingOptions` to keep only the link.
