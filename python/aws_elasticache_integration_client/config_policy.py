# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Config-staleness settings for a :class:`~aws_elasticache_integration_client.session.ElastiCacheIntegrationsSession`."""

from __future__ import annotations

from dataclasses import dataclass

from aws_elasticache_integration_client.exceptions import ElastiCacheIntegrationsConfigError

DEFAULT_STALENESS_DURATION = 3600


@dataclass(frozen=True, kw_only=True, slots=True)
class ConfigPolicy:
    """How long the resolved config stays trusted while refreshes are failing.

    Once ``staleness_duration`` seconds pass with no config confirmed by the server, the next
    refresh that fails drops the connection so a new one re-resolves it. A refresh that succeeds
    restarts the window, so a healthy connection is never dropped.
    """

    staleness_duration: int = DEFAULT_STALENESS_DURATION

    def __post_init__(self) -> None:
        if (
            isinstance(self.staleness_duration, bool)
            or not isinstance(self.staleness_duration, int)
            or self.staleness_duration <= 0
        ):
            raise ElastiCacheIntegrationsConfigError(
                "staleness_duration must be a positive whole number of seconds"
            )
