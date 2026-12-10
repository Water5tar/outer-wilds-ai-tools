"""Synthetic 3D geometry checks for the offline velocity interface, no game physics."""
import unittest
from unittest.mock import Mock

import numpy as np

from approach_planner import ApproachProposal, ApproachState, desired_velocity


class ApproachPlannerTests(unittest.TestCase):
    def setUp(self):
        self.stock = np.zeros(3)
        self.state = ApproachState(self.stock, np.array([4., 0., 0.]), self.stock, 1.)
        self.velocity = np.array([2., 0., 0.])
        self.plan = Mock(return_value=ApproachProposal(self.velocity, (self.velocity, self.state.aim_local)))

    def test_rotating_frame_accounts_for_velocity_at_ship_and_target(self):
        axes = np.array([[0.,-1.,0.], [1.,0.,0.], [0.,0.,1.]])
        origin = np.array([10., 2., 3.])
        translation = np.array([-5., 2., 0.])
        spin = np.array([0., 0., 2.])
        aim = origin + axes @ np.array([3., 0., 0.])
        for ship_offset in ([3.,0.,0.], [7.,0.,1.]):
            ship = origin + axes @ ship_offset
            velocity = translation + np.cross(spin, ship-origin) + axes @ [0.,1.,0.]
            state = ApproachState.from_world(ship=ship, aim=aim, ship_velocity=velocity, origin=origin,
                                             origin_velocity=translation, angular_velocity=spin,
                                             body_to_world=axes, dt=.02)
            np.testing.assert_allclose(state.ship_local, ship_offset)
            np.testing.assert_allclose(state.aim_local, [3.,0.,0.])
            np.testing.assert_allclose(state.velocity_local, [0.,1.,0.])

    def test_open_then_obstructed_swept_volume_with_fixed_start_and_aim(self):
        # Identical horizontal route. Move only the sphere's height. The second
        # segment passes THROUGH the sphere even though both endpoints clear it.
        for height, expected in [(2., self.velocity), (0., self.stock)]:
            centre = np.array([3., height, 0.])
            def swept_gap(start, end, begin_time, end_time):
                segment = end - start
                fraction = np.clip(np.dot(centre-start, segment) / np.dot(segment, segment), 0., 1.)
                return np.linalg.norm(start + fraction*segment - centre) - .75
            sweep = Mock(side_effect=swept_gap)
            output = desired_velocity(self.state, self.stock, self.plan, sweep, phase="approach", enabled=True)
            np.testing.assert_allclose(output, expected)
            self.assertEqual([call.args[2:] for call in sweep.call_args_list], [(0., 1.), (1., 2.)])

    def test_unknown_clearance_and_terminal_phases_leave_stock_in_control(self):
        for phase in ("takeoff", "descent", "contact", "escape", "hold"):
            desired_velocity(self.state, self.stock, self.plan, Mock(), phase=phase, enabled=True)
        desired_velocity(self.state, self.stock, self.plan, Mock(), phase="approach")
        desired_velocity(self.state, self.stock, self.plan, None, phase="approach", enabled=True)
        self.plan.assert_not_called()
        for gap in (None, float("nan"), 0.):
            output = desired_velocity(self.state, self.stock, self.plan, Mock(return_value=gap),
                                      phase="approach", enabled=True)
            np.testing.assert_allclose(output, self.stock)


if __name__ == "__main__":
    unittest.main()
