"""Offline contract for a selected-flight approach planner. Units are metres and seconds."""
from dataclasses import dataclass
from typing import Callable

import numpy as np


@dataclass
class ApproachState:
    ship_local: np.ndarray
    aim_local: np.ndarray
    velocity_local: np.ndarray
    dt: float

    @classmethod
    def from_world(cls, *, ship, aim, ship_velocity, origin, origin_velocity,
                   angular_velocity, body_to_world, dt):
        """origin_velocity is measured at origin; angular_velocity is world rad/s."""
        to_local = np.asarray(body_to_world).T
        arm = np.subtract(ship, origin)
        # Derivative in rotating body axes. A ship fixed above a rotating site
        # has zero local velocity even if its inertial speed is large.
        frame_velocity = origin_velocity + np.cross(angular_velocity, arm)
        return cls(to_local @ arm, to_local @ np.subtract(aim, origin),
                   to_local @ (ship_velocity - frame_velocity), dt)


@dataclass
class ApproachProposal:
    desired_velocity_local: np.ndarray
    # Predicted ship centres at dt, 2*dt, ... in the same body frame.
    centres_local: tuple[np.ndarray, ...]


# Minimum signed gap for the swept ship envelope over a rollout segment.
# Missing geometry, initial overlap ambiguity or a truncated query returns None.
Sweep = Callable[[np.ndarray, np.ndarray, float, float], float | None]
Planner = Callable[[ApproachState, Sweep], ApproachProposal | None]


def desired_velocity(state, stock_velocity, planner: Planner, sweep: Sweep | None, *,
                     phase, enabled=False):
    """Return a body-frame velocity setpoint. The caller owns attitude and landing."""
    if not enabled or phase != "approach" or sweep is None:
        return stock_velocity
    if not np.isfinite(state.dt) or state.dt <= 0:
        return stock_velocity
    for vector in (state.ship_local, state.aim_local, state.velocity_local):
        if np.shape(vector) != (3,) or not np.isfinite(vector).all():
            return stock_velocity
    proposal = planner(state, sweep)
    if proposal is None or not proposal.centres_local:
        return stock_velocity
    velocity = np.asarray(proposal.desired_velocity_local)
    if velocity.shape != (3,) or not np.isfinite(velocity).all():
        return stock_velocity
    start = state.ship_local
    for step, end in enumerate(proposal.centres_local):
        end = np.asarray(end)
        if end.shape != (3,) or not np.isfinite(end).all():
            return stock_velocity
        gap = sweep(start, end, step * state.dt, (step + 1) * state.dt)
        if gap is None or not np.isfinite(gap) or gap <= 0:
            return stock_velocity
        start = end
    return velocity
